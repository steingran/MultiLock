using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MultiLock;

/// <summary>
/// Implementation of the distributed semaphore service that manages slot acquisition and lifecycle.
/// </summary>
public sealed class SemaphoreService : BackgroundService, ISemaphoreService
{
    private readonly ISemaphoreProvider provider;
    private readonly SemaphoreOptions options;
    private readonly ILogger<SemaphoreService> logger;
    private readonly SemaphoreSlim stateLock = new(1, 1);
    private readonly CancellationTokenSource cancellationTokenSource = new();
    private readonly Channel<SemaphoreChangedEventArgs> broadcastChannel;
    private readonly List<Channel<SemaphoreChangedEventArgs>> subscriberChannels = [];
    private readonly object subscriberLock = new();

    private SemaphoreStatus currentStatus;
    private Timer? heartbeatTimer;
    private Timer? acquisitionTimer;
    private readonly Task broadcastTask;
    private volatile bool isDisposed;
    private volatile int activeCallbacks;

    // Number of WaitForSlotAsync calls in progress. Changed with Interlocked, so that a waiter can
    // leave without waiting for stateLock.
    private int activeWaiters;

    // Guards the pair (currentStatus, slotClaim), so that a waiter can claim a held slot without
    // waiting for stateLock (a provider call can hold stateLock for a long time).
    private readonly object claimGate = new();

    // Identifies the caller that owns the slot of this instance. Used only with AutoStart = false.
    // Not null only while currentStatus.IsHolding is true. Null while the slot is held means that
    // a background acquisition got the slot and no caller has taken it yet.
    private object? slotClaim;

    /// <summary>
    /// Initializes a new instance of the <see cref="SemaphoreService"/> class.
    /// </summary>
    /// <param name="provider">The semaphore provider.</param>
    /// <param name="options">The semaphore options.</param>
    /// <param name="logger">The logger.</param>
    public SemaphoreService(
        ISemaphoreProvider provider,
        IOptions<SemaphoreOptions> options,
        ILogger<SemaphoreService> logger)
    {
        this.provider = provider ?? throw new ArgumentNullException(nameof(provider));
        this.options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));

        this.options.Validate();

        HolderId = this.options.HolderId ?? Environment.MachineName + "-" + Guid.NewGuid().ToString("N")[..8];
        currentStatus = SemaphoreStatus.Unknown(this.options.MaxCount);

        var channelOptions = new UnboundedChannelOptions
        {
            SingleWriter = true,
            SingleReader = true
        };
        broadcastChannel = Channel.CreateUnbounded<SemaphoreChangedEventArgs>(channelOptions);
        broadcastTask = Task.Run(BroadcastEventsAsync);

        this.logger.LogInformation(
            "Semaphore service initialized for holder {HolderId} on semaphore {SemaphoreName} (max: {MaxCount})",
            HolderId, this.options.SemaphoreName, this.options.MaxCount);
    }

    /// <inheritdoc />
    public SemaphoreStatus CurrentStatus => currentStatus;

    /// <inheritdoc />
    public bool IsHolding => currentStatus.IsHolding;

    /// <inheritdoc />
    public long? FencingToken => currentStatus.FencingToken;

    /// <inheritdoc />
    public string HolderId { get; }

    /// <inheritdoc />
    public string SemaphoreName => options.SemaphoreName;

    /// <inheritdoc />
    public int MaxCount => options.MaxCount;

    // BackgroundService.ExecuteAsync is abstract and must be implemented, but acquisition is driven
    // entirely through StartAsync so this method is never reached via the normal hosted-service path.
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.CompletedTask;

    /// <inheritdoc />
    public override async Task StartAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        // When AutoStart is false the caller drives acquisition manually via TryAcquireAsync().
        if (!options.AutoStart)
            return;

        await stateLock.WaitAsync(cancellationToken);
        try
        {
            if (heartbeatTimer != null || acquisitionTimer != null)
                return;

            logger.LogInformation("Starting semaphore service for holder {HolderId}", HolderId);
            await StartAcquisitionProcessAsync(cancellationToken);
        }
        finally
        {
            stateLock.Release();
        }
    }

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (isDisposed)
            return;

        await stateLock.WaitAsync(cancellationToken);
        try
        {
            logger.LogInformation("Stopping semaphore service for holder {HolderId}", HolderId);

            if (currentStatus.IsHolding)
            {
                try
                {
                    await provider.ReleaseAsync(options.SemaphoreName, HolderId, cancellationToken);
                    UpdateStatus(SemaphoreStatus.Waiting(Math.Max(0, currentStatus.CurrentCount - 1), options.MaxCount, null));
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to release slot during shutdown");
                }
            }

            broadcastChannel.Writer.TryComplete();
            await broadcastTask.WaitAsync(cancellationToken);

            // Complete the per-subscriber channels too. Waiters in WaitForSlotAsync /
            // GetStatusChangesAsync block on their own channel, not on the broadcast reader, so
            // completing only the broadcast channel would leave them hanging until DisposeAsync.
            // Each enumerator removes itself from the list in its finally block once completed.
            lock (subscriberLock)
            {
                foreach (Channel<SemaphoreChangedEventArgs> channel in subscriberChannels)
                    channel.Writer.TryComplete();
            }

            await cancellationTokenSource.CancelAsync();

            await DisposeTimersAsync();
        }
        finally
        {
            stateLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<bool> TryAcquireAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        (bool acquired, _, _) = await TryAcquireForCallerAsync(cancellationToken);
        return acquired;
    }

    /// <summary>
    /// Acquires the slot for one caller. With AutoStart = false the result includes the claim that
    /// identifies this caller as the owner of the slot. With AutoStart = true the slot belongs to
    /// the service and the claim is null. The fencing token is read while stateLock is held, so it
    /// is the token of the slot that this call acquired or took over.
    /// </summary>
    private async Task<(bool Acquired, object? Claim, long? FencingToken)> TryAcquireForCallerAsync(CancellationToken cancellationToken)
    {
        await stateLock.WaitAsync(cancellationToken);
        try
        {
            if (options.AutoStart)
            {
                return await TryAcquireInternalAsync(null, cancellationToken)
                    ? (true, null, currentStatus.FencingToken)
                    : (false, null, null);
            }

            var claim = new object();

            lock (claimGate)
            {
                // Another caller in this process owns the slot.
                if (slotClaim != null)
                    return (false, null, null);

                // The slot is held but no caller owns it (a background acquisition for a waiter that
                // has left). Take it without a provider call; the heartbeat keeps it.
                if (currentStatus.IsHolding)
                {
                    slotClaim = claim;
                    return (true, claim, currentStatus.FencingToken);
                }
            }

            // The slot is not held, so no waiter can claim it before the Holding status is
            // published, and that status is published together with this claim.
            // Each status change occurs while stateLock is held, so the status still is the one that
            // this acquisition published.
            bool acquired = await TryAcquireInternalAsync(claim, cancellationToken);
            return acquired ? (true, claim, currentStatus.FencingToken) : (false, null, null);
        }
        finally
        {
            stateLock.Release();
        }
    }

    /// <inheritdoc />
    public Task ReleaseAsync(CancellationToken cancellationToken = default) =>
        ReleaseCoreAsync(null, cancellationToken);

    /// <summary>
    /// Releases the held slot. When <paramref name="requiredClaim"/> is not null, the slot is
    /// released only if that claim still owns it. This prevents that an old scope releases the slot
    /// of a later caller.
    /// </summary>
    private async Task ReleaseCoreAsync(object? requiredClaim, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();

        await stateLock.WaitAsync(cancellationToken);
        try
        {
            if (!currentStatus.IsHolding)
                return;

            if (requiredClaim != null)
            {
                // slotClaim changes from one claim to a different one only under stateLock, so the
                // result of this check stays correct until the release is complete.
                lock (claimGate)
                {
                    if (!ReferenceEquals(slotClaim, requiredClaim))
                        return;
                }
            }

            await ExecuteWithRetryAsync(
                async ct => await provider.ReleaseAsync(options.SemaphoreName, HolderId, ct),
                "release slot",
                cancellationToken);

            UpdateStatus(SemaphoreStatus.Waiting(Math.Max(0, currentStatus.CurrentCount - 1), options.MaxCount, null));

            await DisposeHeartbeatTimerAsync();

            // With AutoStart = false the caller controls acquisition. Do not take the slot back in
            // the background after a release, unless a WaitForSlotAsync call is waiting for it. Such
            // a waiter gets an immediate attempt, so that it does not wait for a full interval.
            if (ShouldAcquireInBackground)
                StartAcquisitionTimer(options.AutoStart ? null : TimeSpan.Zero);
        }
        finally
        {
            stateLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<SemaphoreAcquisition?> AcquireScopeAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        (bool acquired, object? claim, long? fencingToken) = await TryAcquireForCallerAsync(cancellationToken);
        if (!acquired)
            return null;

        // Release through the service (not the provider directly) so disposing the scope also stops
        // the heartbeat timer and updates the published status, keeping lifecycle state consistent.
        // With AutoStart = false the scope releases only its own claim: if the slot was released or
        // lost in the meantime and another caller owns it now, disposing this scope does nothing.
        return new SemaphoreAcquisition(
            HolderId,
            DateTimeOffset.UtcNow,
            options.Metadata,
            fencingToken,
            () => new ValueTask(ReleaseCoreAsync(claim, CancellationToken.None)),
            logger);
    }

    /// <inheritdoc />
    public async Task WaitForSlotAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        // Register as a waiter BEFORE subscribing. If this throws (cancellation), no enumerator
        // exists yet that would need to be cancelled and drained.
        await BeginWaitAsync(cancellationToken);
        try
        {
            await WaitForSlotCoreAsync(cancellationToken);
        }
        finally
        {
            EndWait();
        }
    }

    private async Task WaitForSlotCoreAsync(CancellationToken cancellationToken)
    {
        // Subscribe BEFORE checking for a held slot to close a TOCTOU window: IsHolding could
        // transition true between our check and the subscription registration, causing us
        // to miss the broadcast and wait indefinitely. GetStatusChangesAsyncCoreImpl
        // registers the subscriber channel synchronously (inside a lock, before any yield),
        // so by the time MoveNextAsync() suspends the subscription is already in place.
        //
        // A localCts is used so that when IsHolding is already true we can cancel the
        // pending MoveNextAsync before the await-using disposes the enumerator. Without
        // cancellation, DisposeAsync throws NotSupportedException because it cannot
        // interrupt a ReadAllAsync awaiting an uncancellable token.
        using var localCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var subscriptionRegistered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        IAsyncEnumerator<SemaphoreChangedEventArgs> enumerator =
            GetStatusChangesAsyncCore(localCts.Token, subscriptionRegistered)
                .GetAsyncEnumerator(CancellationToken.None);

        await using (enumerator)
        {
            // Drive the state machine synchronously to the first suspension point, which
            // registers the subscription and sets subscriptionRegistered before any await.
            ValueTask<bool> pending = enumerator.MoveNextAsync();

            // subscriptionRegistered is already complete — check IsHolding with the guarantee
            // that any concurrent transition will be delivered to our subscriber channel.
            if (TryTakeHeldSlotForWaiter())
            {
                // Cancel the pending MoveNextAsync so DisposeAsync can interrupt ReadAllAsync.
                localCts.Cancel();
                try { await pending; } catch (OperationCanceledException) { }
                return;
            }

            while (await pending)
            {
                if (WaiterGetsSlot(enumerator.Current))
                    return;
                pending = enumerator.MoveNextAsync();
            }
        }

        // The enumerator completes normally only when the broadcast channel is closed (disposal).
        // A cancelled token throws OperationCanceledException and never reaches here.
        throw new ObjectDisposedException(nameof(SemaphoreService));
    }

    /// <inheritdoc />
    public async Task<bool> WaitForSlotAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        using var timeoutCts = new CancellationTokenSource(timeout);
        // localCts combines the caller's token, the timeout, and the "already holding" early-exit.
        using var localCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        // Register as a waiter BEFORE subscribing — see WaitForSlotAsync overload for rationale.
        try
        {
            await BeginWaitAsync(localCts.Token);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        try
        {
            return await WaitForSlotCoreAsync(timeoutCts, localCts, cancellationToken);
        }
        finally
        {
            EndWait();
        }
    }

    private async Task<bool> WaitForSlotCoreAsync(
        CancellationTokenSource timeoutCts,
        CancellationTokenSource localCts,
        CancellationToken cancellationToken)
    {
        var subscriptionRegistered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Subscribe BEFORE checking IsHolding — see WaitForSlotAsync overload for rationale.
        IAsyncEnumerator<SemaphoreChangedEventArgs> enumerator =
            GetStatusChangesAsyncCore(localCts.Token, subscriptionRegistered)
                .GetAsyncEnumerator(CancellationToken.None);

        await using (enumerator)
        {
            ValueTask<bool> pending = enumerator.MoveNextAsync();

            if (TryTakeHeldSlotForWaiter())
            {
                localCts.Cancel();
                try { await pending; } catch (OperationCanceledException) { }
                return true;
            }

            try
            {
                while (await pending)
                {
                    if (WaiterGetsSlot(enumerator.Current))
                        return true;
                    pending = enumerator.MoveNextAsync();
                }
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return false;
            }
        }

        // The enumerator completes normally only when the broadcast channel is closed (disposal).
        throw new ObjectDisposedException(nameof(SemaphoreService));
    }

    /// <inheritdoc />
    public async Task<SemaphoreInfo?> GetSemaphoreInfoAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        int currentCount = await provider.GetCurrentCountAsync(options.SemaphoreName, options.HeartbeatTimeout, cancellationToken);
        IReadOnlyList<SemaphoreHolder> holders = await provider.GetHoldersAsync(options.SemaphoreName, cancellationToken);

        return new SemaphoreInfo(options.SemaphoreName, options.MaxCount, currentCount, holders);
    }

    /// <inheritdoc />
    public IAsyncEnumerable<SemaphoreChangedEventArgs> GetStatusChangesAsync(CancellationToken cancellationToken = default)
        => GetStatusChangesAsyncCore(cancellationToken, subscriberRegistered: null);

    internal IAsyncEnumerable<SemaphoreChangedEventArgs> GetStatusChangesAsyncCore(
        CancellationToken cancellationToken,
        TaskCompletionSource? subscriberRegistered)
    {
        return GetStatusChangesAsyncCoreImpl(cancellationToken, subscriberRegistered);
    }

    private async IAsyncEnumerable<SemaphoreChangedEventArgs> GetStatusChangesAsyncCoreImpl(
        [EnumeratorCancellation] CancellationToken cancellationToken,
        TaskCompletionSource? subscriberRegistered)
    {
        ThrowIfDisposed();

        var subscriberChannel = Channel.CreateUnbounded<SemaphoreChangedEventArgs>(new UnboundedChannelOptions
        {
            SingleWriter = true,
            SingleReader = true
        });

        lock (subscriberLock)
        {
            subscriberChannels.Add(subscriberChannel);
        }

        subscriberRegistered?.TrySetResult();

        try
        {
            await foreach (SemaphoreChangedEventArgs eventArgs in subscriberChannel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return eventArgs;
            }
        }
        finally
        {
            lock (subscriberLock)
            {
                subscriberChannels.Remove(subscriberChannel);
            }
            subscriberChannel.Writer.TryComplete();
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Prefer <see cref="DisposeAsync"/> in async contexts. This synchronous path blocks the
    /// calling thread and should not be used when a synchronization context is active.
    /// </remarks>
    public override void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
        base.Dispose();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (isDisposed)
            return;

        isDisposed = true;
        await cancellationTokenSource.CancelAsync();
        await DisposeTimersAsync();

        var waitStart = DateTime.UtcNow;
        var maxWait = TimeSpan.FromSeconds(10);

        while (activeCallbacks > 0 && DateTime.UtcNow - waitStart < maxWait)
            await Task.Delay(10).ConfigureAwait(false);

        if (activeCallbacks > 0)
        {
            logger.LogWarning(
                "Disposing SemaphoreService with {ActiveCallbacks} active callbacks still running after {MaxWait}s timeout",
                activeCallbacks, maxWait.TotalSeconds);
        }

        stateLock.Dispose();
        cancellationTokenSource.Dispose();
        broadcastChannel.Writer.TryComplete();

        try
        {
            await broadcastTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected when the service is cancelled during disposal.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Error draining broadcast task during disposal");
        }

        lock (subscriberLock)
        {
            foreach (Channel<SemaphoreChangedEventArgs> channel in subscriberChannels)
                channel.Writer.TryComplete();
            subscriberChannels.Clear();
        }

        try
        {
            provider.Dispose();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Error disposing provider");
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(isDisposed, this);
    }

    /// <summary>
    /// Gets a value indicating whether the service may acquire a slot without a direct call from
    /// the caller. This is the case when <see cref="SemaphoreOptions.AutoStart"/> is true, or while
    /// a <c>WaitForSlotAsync</c> call is in progress.
    /// </summary>
    private bool ShouldAcquireInBackground => options.AutoStart || Volatile.Read(ref activeWaiters) > 0;

    /// <summary>
    /// Registers a waiter. With AutoStart = false no acquisition timer runs, so the waiter starts
    /// one (with an immediate first attempt) to make the wait able to complete.
    /// </summary>
    private async Task BeginWaitAsync(CancellationToken cancellationToken)
    {
        // With AutoStart = true the service acquires in the background in all cases.
        if (options.AutoStart)
        {
            Interlocked.Increment(ref activeWaiters);
            return;
        }

        // Register under stateLock, also when another caller holds the slot. ReleaseAsync reads the
        // number of waiters under the same lock, so it either sees this waiter and starts the
        // acquisition timer, or it completes first and the timer starts here.
        await stateLock.WaitAsync(cancellationToken);
        try
        {
            Interlocked.Increment(ref activeWaiters);

            if (!currentStatus.IsHolding)
                StartAcquisitionTimer(TimeSpan.Zero);
        }
        finally
        {
            stateLock.Release();
        }
    }

    /// <summary>
    /// Removes a waiter. This does not wait for stateLock, so a wait that timed out or was
    /// cancelled returns immediately. With AutoStart = false, the next acquisition timer callback
    /// sees that no caller waits for a slot and stops the timer.
    /// </summary>
    private void EndWait() => Interlocked.Decrement(ref activeWaiters);

    /// <summary>
    /// Gives the held slot to a waiter. With AutoStart = true the slot belongs to the service, so
    /// each waiter completes while the service holds it. With AutoStart = false only one caller owns
    /// the slot: the waiter gets it only if the slot is held and no caller owns it.
    /// </summary>
    private bool TryTakeHeldSlotForWaiter()
    {
        if (options.AutoStart)
            return currentStatus.IsHolding;

        lock (claimGate)
        {
            if (!currentStatus.IsHolding || slotClaim != null)
                return false;

            slotClaim = new object();
            return true;
        }
    }

    private bool WaiterGetsSlot(SemaphoreChangedEventArgs change)
    {
        if (!change.AcquiredSlot)
            return false;

        // With AutoStart = false another caller can take the slot first. Then this waiter continues
        // to wait: the next background acquisition publishes a new AcquiredSlot event.
        return options.AutoStart || TryTakeHeldSlotForWaiter();
    }

    private async Task StartAcquisitionProcessAsync(CancellationToken cancellationToken)
    {
        await TryAcquireInternalAsync(null, cancellationToken);

        if (currentStatus.IsHolding)
            StartHeartbeatTimer();
        else
            StartAcquisitionTimer();
    }

    /// <param name="claim">
    /// The caller that owns the slot if the acquisition succeeds, or null for a background
    /// acquisition and for AutoStart = true.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    private async Task<bool> TryAcquireInternalAsync(object? claim, CancellationToken cancellationToken)
    {
        // The acquire + count below are not a single atomic provider call, so ExecuteWithRetryAsync
        // may re-run TryAcquireAsync after a transient failure of the count call. This is safe only
        // because every provider treats a re-acquire by the same holderId as an idempotent renewal
        // rather than a second slot; do not weaken that invariant in provider implementations.
        return await ExecuteWithRetryAsync(
            async ct =>
            {
                // A provider that supplies fencing tokens returns the token of the slot. A re-acquire
                // after a transient failure is a renewal and returns the same token. Other providers
                // give no token.
                SemaphoreAcquireResult result = provider is IFencingTokenSemaphoreProvider fencingProvider
                    ? await fencingProvider.TryAcquireWithFencingTokenAsync(
                        options.SemaphoreName,
                        HolderId,
                        options.MaxCount,
                        options.Metadata,
                        options.HeartbeatTimeout,
                        ct)
                    : new SemaphoreAcquireResult(
                        await provider.TryAcquireAsync(
                            options.SemaphoreName,
                            HolderId,
                            options.MaxCount,
                            options.Metadata,
                            options.HeartbeatTimeout,
                            ct),
                        null);

                int currentCount = await provider.GetCurrentCountAsync(options.SemaphoreName, options.HeartbeatTimeout, ct);

                if (result.Acquired)
                {
                    UpdateStatus(SemaphoreStatus.Holding(currentCount, options.MaxCount, result.FencingToken), claim);

                    await DisposeAcquisitionTimerAsync();
                    StartHeartbeatTimer();

                    logger.LogInformation("Successfully acquired slot for holder {HolderId}", HolderId);
                    return true;
                }
                else
                {
                    UpdateStatus(SemaphoreStatus.Waiting(currentCount, options.MaxCount, DateTimeOffset.UtcNow.Add(options.AcquisitionInterval)));

                    logger.LogDebug("Failed to acquire slot for holder {HolderId}. Semaphore is full.", HolderId);
                    return false;
                }
            },
            "acquire slot",
            cancellationToken);
    }

    private async Task<T> ExecuteWithRetryAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        string operationName,
        CancellationToken cancellationToken)
    {
        int attempt = 0;
        Exception? lastException = null;

        while (attempt <= options.MaxRetryAttempts)
        {
            try
            {
                return await operation(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastException = ex;
                attempt++;

                if (attempt > options.MaxRetryAttempts)
                {
                    logger.LogWarning(
                        ex,
                        "Failed to {OperationName} for holder {HolderId} after {Attempts} attempts",
                        operationName, HolderId, attempt);
                    break;
                }

                TimeSpan delay = CalculateBackoffDelay(attempt);

                if (options.EnableDetailedLogging)
                    logger.LogDebug(
                        ex,
                        "Attempt {Attempt} to {OperationName} for holder {HolderId} failed. Retrying in {Delay}ms",
                        attempt, operationName, HolderId, delay.TotalMilliseconds);

                await Task.Delay(delay, cancellationToken);
            }
        }

        // All attempts exhausted — re-throw so callers can distinguish a provider error
        // from a legitimate "not acquired / not holding" false return.
        throw lastException!;
    }

    private async Task ExecuteWithRetryAsync(
        Func<CancellationToken, Task> operation,
        string operationName,
        CancellationToken cancellationToken)
    {
        await ExecuteWithRetryAsync(
            async ct =>
            {
                await operation(ct);
                return true;
            },
            operationName,
            cancellationToken);
    }

    private TimeSpan CalculateBackoffDelay(int attempt)
    {
        // Exponential backoff with jitter: baseDelay * 2^(attempt-1) + random jitter
        double exponentialMs = options.RetryBaseDelay.TotalMilliseconds * Math.Pow(2, attempt - 1);
        double jitterMs = Random.Shared.NextDouble() * options.RetryBaseDelay.TotalMilliseconds;
        double totalMs = exponentialMs + jitterMs;

        // Cap at max delay
        double cappedMs = Math.Min(totalMs, options.RetryMaxDelay.TotalMilliseconds);

        return TimeSpan.FromMilliseconds(cappedMs);
    }

    private void StartHeartbeatTimer()
    {
        heartbeatTimer?.Dispose();
        heartbeatTimer = new Timer(
            HeartbeatTimerCallback,
            null,
            options.HeartbeatInterval,
            options.HeartbeatInterval);
    }

    private void StartAcquisitionTimer(TimeSpan? dueTime = null)
    {
        acquisitionTimer?.Dispose();
        acquisitionTimer = new Timer(
            AcquisitionTimerCallback,
            null,
            dueTime ?? options.AcquisitionInterval,
            options.AcquisitionInterval);
    }

    private async void HeartbeatTimerCallback(object? state)
    {
        if (isDisposed)
            return;

        Interlocked.Increment(ref activeCallbacks);
        try
        {
            await HeartbeatCallbackAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unhandled exception in heartbeat timer callback for holder {HolderId}", HolderId);
        }
        finally
        {
            Interlocked.Decrement(ref activeCallbacks);
        }
    }

    private async void AcquisitionTimerCallback(object? state)
    {
        if (isDisposed)
            return;

        Interlocked.Increment(ref activeCallbacks);
        try
        {
            await AcquisitionCallbackAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unhandled exception in acquisition timer callback for holder {HolderId}", HolderId);
        }
        finally
        {
            Interlocked.Decrement(ref activeCallbacks);
        }
    }

    private async Task HeartbeatCallbackAsync()
    {
        if (isDisposed || cancellationTokenSource.Token.IsCancellationRequested)
            return;

        try
        {
            await stateLock.WaitAsync(cancellationTokenSource.Token);
            try
            {
                if (isDisposed)
                    return;

                if (!currentStatus.IsHolding)
                    return;

                bool heartbeatSuccessful = await ExecuteWithRetryAsync(
                    async ct => await provider.UpdateHeartbeatAsync(
                        options.SemaphoreName,
                        HolderId,
                        options.Metadata,
                        ct),
                    "update heartbeat",
                    cancellationTokenSource.Token);

                if (!heartbeatSuccessful)
                {
                    logger.LogWarning("Lost slot for holder {HolderId}", HolderId);

                    int currentCount = await provider.GetCurrentCountAsync(options.SemaphoreName, options.HeartbeatTimeout, cancellationTokenSource.Token);
                    // With AutoStart = false the service does not take a lost slot back by itself.
                    bool acquireAgain = ShouldAcquireInBackground;
                    DateTimeOffset? nextAttempt = acquireAgain ? DateTimeOffset.UtcNow.Add(options.AcquisitionInterval) : null;
                    UpdateStatus(SemaphoreStatus.Waiting(currentCount, options.MaxCount, nextAttempt));

                    await DisposeHeartbeatTimerAsync();

                    if (acquireAgain)
                        StartAcquisitionTimer();
                }
                else if (options.EnableDetailedLogging)
                {
                    logger.LogDebug("Heartbeat successful for holder {HolderId}", HolderId);
                }
            }
            finally
            {
                stateLock.Release();
            }
        }
        catch (ObjectDisposedException)
        {
            // Expected during disposal
        }
        catch (OperationCanceledException)
        {
            // Expected during cancellation
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Error during heartbeat for holder {HolderId}", HolderId);
        }
    }

    private async Task AcquisitionCallbackAsync()
    {
        if (isDisposed || cancellationTokenSource.Token.IsCancellationRequested)
            return;

        try
        {
            await stateLock.WaitAsync(cancellationTokenSource.Token);
            try
            {
                if (isDisposed)
                    return;

                if (currentStatus.IsHolding)
                    return;

                // With AutoStart = false the timer runs only for WaitForSlotAsync callers. When the
                // last waiter has left, stop the timer and do not acquire a slot that no caller
                // waits for.
                if (!ShouldAcquireInBackground)
                {
                    await DisposeAcquisitionTimerAsync();
                    return;
                }

                await TryAcquireInternalAsync(null, cancellationTokenSource.Token);
            }
            finally
            {
                stateLock.Release();
            }
        }
        catch (ObjectDisposedException)
        {
            // Expected during disposal
        }
        catch (OperationCanceledException)
        {
            // Expected during cancellation
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Error during acquisition attempt for holder {HolderId}", HolderId);
        }
    }

    private void UpdateStatus(SemaphoreStatus newStatus, object? claim = null)
    {
        SemaphoreStatus previousStatus;

        // The status and the owner change together. A status that is not Holding always removes the
        // owner, so a release, a lost heartbeat and a stop all end the claim of the caller.
        lock (claimGate)
        {
            previousStatus = currentStatus;
            currentStatus = newStatus;
            slotClaim = newStatus.IsHolding ? claim : null;
        }

        var eventArgs = new SemaphoreChangedEventArgs(previousStatus, newStatus);

        if (!broadcastChannel.Writer.TryWrite(eventArgs))
            logger.LogWarning("Failed to write semaphore change event to broadcast channel. Channel may be completed.");
    }

    private async Task BroadcastEventsAsync()
    {
        await foreach (SemaphoreChangedEventArgs eventArgs in broadcastChannel.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            lock (subscriberLock)
            {
                foreach (Channel<SemaphoreChangedEventArgs> channel in subscriberChannels)
                    channel.Writer.TryWrite(eventArgs);
            }
        }
    }

    private async Task DisposeTimersAsync()
    {
        await DisposeHeartbeatTimerAsync();
        await DisposeAcquisitionTimerAsync();
    }

    private async Task DisposeHeartbeatTimerAsync()
    {
        if (heartbeatTimer != null)
        {
            await heartbeatTimer.DisposeAsync().ConfigureAwait(false);
            heartbeatTimer = null;
        }
    }

    private async Task DisposeAcquisitionTimerAsync()
    {
        if (acquisitionTimer != null)
        {
            await acquisitionTimer.DisposeAsync().ConfigureAwait(false);
            acquisitionTimer = null;
        }
    }
}
