using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MultiLock;

/// <summary>
/// Gives distributed semaphores on keys that are known only at run time. See <see cref="ISemaphoreFactory"/>.
/// </summary>
/// <remarks>
/// <para>
/// All keys share one provider. The factory is not a hosted service: it does no work until a caller acquires a
/// key, and each <see cref="SemaphoreLease"/> renews its own slot. Disposing the factory releases the leases
/// that are not disposed yet.
/// </para>
/// <para>
/// The factory does not dispose the provider. The dependency injection methods register the provider as a
/// singleton, so the container disposes it after the factory.
/// </para>
/// </remarks>
public sealed class SemaphoreFactory : ISemaphoreFactory, IAsyncDisposable, IDisposable
{
    private const double maxJitter = 0.2;

    private readonly ISemaphoreProvider provider;
    private readonly SemaphoreFactoryOptions options;
    private readonly ILogger<SemaphoreFactory> logger;
    private readonly TimeProvider timeProvider;
    private readonly IReadOnlyDictionary<string, string> metadata;
    private readonly string holderIdPrefix;
    private readonly KeyedLocalGate localGate;
    private readonly CancellationTokenSource stopping = new();
    private readonly HashSet<SemaphoreLease> activeLeases = [];
    private readonly object leaseLock = new();

    // Written under leaseLock, so that a lease is either registered before disposal starts or refused.
    private volatile bool isDisposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="SemaphoreFactory"/> class.
    /// </summary>
    /// <param name="provider">The semaphore provider. The factory does not dispose it.</param>
    /// <param name="options">The factory options.</param>
    /// <param name="logger">The logger.</param>
    /// <remarks>The factory uses the system clock (<see cref="TimeProvider.System"/>).</remarks>
    public SemaphoreFactory(
        ISemaphoreProvider provider,
        IOptions<SemaphoreFactoryOptions> options,
        ILogger<SemaphoreFactory> logger)
        : this(provider, options, logger, TimeProvider.System)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SemaphoreFactory"/> class that uses the given clock.
    /// </summary>
    /// <param name="provider">The semaphore provider. The factory does not dispose it.</param>
    /// <param name="options">The factory options.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="timeProvider">
    /// The clock for heartbeats, acquisition attempts, retry delays and wait timeouts. Give the provider the same
    /// clock. The dependency injection methods do this.
    /// </param>
    [ActivatorUtilitiesConstructor]
    public SemaphoreFactory(
        ISemaphoreProvider provider,
        IOptions<SemaphoreFactoryOptions> options,
        ILogger<SemaphoreFactory> logger,
        TimeProvider timeProvider)
    {
        this.provider = provider ?? throw new ArgumentNullException(nameof(provider));
        this.options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        this.timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

        this.options.Validate();

        // A copy, so that a later change of the options does not change the metadata of leases.
        metadata = new Dictionary<string, string>(this.options.Metadata);
        holderIdPrefix = this.options.HolderId ?? DefaultHolderIdPrefix();
        localGate = new KeyedLocalGate(this.options.MaxCount);
    }

    /// <inheritdoc />
    public string Name => options.Name;

    /// <inheritdoc />
    public int MaxCount => options.MaxCount;

    internal TimeSpan HeartbeatInterval => options.HeartbeatInterval;

    internal TimeSpan HeartbeatTimeout => options.HeartbeatTimeout;

    internal DateTimeOffset UtcNow => timeProvider.GetUtcNow();

    /// <summary>
    /// The number of keys that callers in this process hold or wait for. For tests.
    /// </summary>
    internal int LocalKeyCount => localGate.Count;

    /// <summary>
    /// The number of leases that are not disposed. For tests.
    /// </summary>
    internal int ActiveLeaseCount
    {
        get
        {
            lock (leaseLock)
            {
                return activeLeases.Count;
            }
        }
    }

    /// <inheritdoc />
    public string GetSemaphoreName(string key) => SemaphoreKeyEncoder.Encode(options.Name, key);

    /// <inheritdoc />
    public Task<SemaphoreLease?> TryAcquireAsync(string key, CancellationToken cancellationToken = default) =>
        AcquireCoreAsync(key, TimeSpan.Zero, cancellationToken);

    /// <inheritdoc />
    public Task<SemaphoreLease?> TryAcquireAsync(string key, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "The timeout must be zero or positive, or Timeout.InfiniteTimeSpan.");

        return AcquireCoreAsync(key, timeout, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<SemaphoreLease> AcquireAsync(string key, CancellationToken cancellationToken = default)
    {
        SemaphoreLease? lease = await AcquireCoreAsync(key, Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);

        // An infinite wait ends only with a lease or an exception.
        return lease ?? throw new InvalidOperationException("The wait for a slot ended without a slot.");
    }

    /// <inheritdoc />
    public async Task<SemaphoreInfo> GetSemaphoreInfoAsync(string key, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        string semaphoreName = GetSemaphoreName(key);

        int currentCount = await provider.GetCurrentCountAsync(semaphoreName, options.HeartbeatTimeout, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<SemaphoreHolder> holders = await provider.GetHoldersAsync(semaphoreName, cancellationToken).ConfigureAwait(false);

        return new SemaphoreInfo(semaphoreName, options.MaxCount, currentCount, holders);
    }

    /// <summary>
    /// Releases the leases that are not disposed and refuses new acquisitions.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        SemaphoreLease[] leases;
        lock (leaseLock)
        {
            if (isDisposed)
                return;

            isDisposed = true;
            leases = [.. activeLeases];
        }

        // Ends the waits of callers and stops the heartbeats of all leases.
        await stopping.CancelAsync().ConfigureAwait(false);

        // The wait is a guard against a store that hangs, so it uses real time: a fake clock that nobody moves on
        // must not block disposal.
        var maxWait = TimeSpan.FromSeconds(10);
        try
        {
            await Task.WhenAll(leases.Select(lease => lease.DisposeAsync().AsTask()))
                .WaitAsync(maxWait, TimeProvider.System)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            logger.LogWarning(
                "Disposing semaphore factory {FactoryName} with releases still running after {MaxWait}s. The slots expire after the heartbeat timeout",
                options.Name, maxWait.TotalSeconds);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Prefer <see cref="DisposeAsync"/> in async contexts. This synchronous path blocks the calling thread and
    /// should not be used when a synchronization context is active.
    /// </remarks>
    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private async Task<SemaphoreLease?> AcquireCoreAsync(string key, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        string semaphoreName = GetSemaphoreName(key);
        cancellationToken.ThrowIfCancellationRequested();
        long startedAt = timeProvider.GetTimestamp();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopping.Token);
        CancellationToken token = linked.Token;

        SemaphoreSlim localPermit = localGate.Rent(semaphoreName);
        bool hasPermit = false;
        bool transferred = false;
        try
        {
            // Callers in this process that want the same key wait here, not in the store.
            hasPermit = await WaitForLocalPermitAsync(localPermit, timeout, startedAt, token).ConfigureAwait(false);
            if (!hasPermit)
                return null;

            string holderId = $"{holderIdPrefix}-{Guid.NewGuid():N}";
            while (true)
            {
                DateTimeOffset attemptStartedAt = timeProvider.GetUtcNow();
                SemaphoreAcquireResult result = await AcquireOnceAsync(semaphoreName, holderId, token).ConfigureAwait(false);

                if (result.Acquired)
                {
                    // From here the lease owns the permit and the reference, also when CreateLeaseAsync throws.
                    transferred = true;
                    return await CreateLeaseAsync(
                        key, semaphoreName, holderId, attemptStartedAt, result.FencingToken, localPermit).ConfigureAwait(false);
                }

                TimeSpan? remaining = Remaining(timeout, startedAt);
                if (remaining <= TimeSpan.Zero)
                    return null;

                TimeSpan delay = JitteredAcquisitionInterval();
                if (remaining < delay)
                    delay = remaining.Value;

                await Task.Delay(delay, timeProvider, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(SemaphoreFactory));
        }
        finally
        {
            // A lease that was created owns the permit and the reference, and gives them back when it is released.
            if (!transferred)
            {
                if (hasPermit)
                    localPermit.Release();
                localGate.Return(semaphoreName);
            }
        }
    }

    private async Task<SemaphoreLease> CreateLeaseAsync(
        string key,
        string semaphoreName,
        string holderId,
        DateTimeOffset acquiredAt,
        long? fencingToken,
        SemaphoreSlim localPermit)
    {
        var lease = new SemaphoreLease(
            this, key, semaphoreName, holderId, acquiredAt, fencingToken, metadata, localPermit, timeProvider, logger, stopping.Token);

        bool registered;
        lock (leaseLock)
        {
            registered = !isDisposed;
            if (registered)
                activeLeases.Add(lease);
        }

        if (!registered)
        {
            // The factory was disposed while the slot was acquired. Give the slot back. The lease releases the
            // permit and the reference when it is released.
            await lease.DisposeAsync().ConfigureAwait(false);
            throw new ObjectDisposedException(nameof(SemaphoreFactory));
        }

        await lease.StartRenewalAsync().ConfigureAwait(false);

        if (options.EnableDetailedLogging)
            logger.LogDebug(
                "Acquired {SemaphoreName} for holder {HolderId} (fencing token {FencingToken})",
                semaphoreName, holderId, fencingToken);

        return lease;
    }

    private async Task<bool> WaitForLocalPermitAsync(
        SemaphoreSlim localPermit,
        TimeSpan timeout,
        long startedAt,
        CancellationToken cancellationToken)
    {
        if (timeout == Timeout.InfiniteTimeSpan)
        {
            await localPermit.WaitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (localPermit.Wait(0, CancellationToken.None))
            return true;

        TimeSpan remaining = Remaining(timeout, startedAt)!.Value;
        if (remaining <= TimeSpan.Zero)
            return false;

        // SemaphoreSlim measures its own timeouts with the system clock. Use the injected clock instead.
        using var timeoutSource = new CancellationTokenSource(remaining, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
        try
        {
            await localPermit.WaitAsync(linked.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<SemaphoreAcquireResult> AcquireOnceAsync(string semaphoreName, string holderId, CancellationToken cancellationToken)
    {
        try
        {
            // A retry after a transient failure is safe: a provider treats a second acquisition by the same
            // holder ID as a renewal, also when the first one reached the store.
            return await ExecuteWithRetryAsync(
                async ct => provider is IFencingTokenSemaphoreProvider fencingProvider
                    ? await fencingProvider.TryAcquireWithFencingTokenAsync(
                        semaphoreName, holderId, options.MaxCount, metadata, options.HeartbeatTimeout, ct).ConfigureAwait(false)
                    : new SemaphoreAcquireResult(
                        await provider.TryAcquireAsync(
                            semaphoreName, holderId, options.MaxCount, metadata, options.HeartbeatTimeout, ct).ConfigureAwait(false),
                        null),
                "acquire",
                semaphoreName,
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // The store may have given the slot before the call failed or was cancelled. Release it, so that it
            // does not block the key until it expires. Do not wait: the store may be the reason for the failure.
            _ = ReleaseQuietlyAsync(semaphoreName, holderId);
            throw;
        }
    }

    internal Task<bool> RenewAsync(SemaphoreLease lease, CancellationToken cancellationToken) =>
        ExecuteWithRetryAsync(
            ct => provider.UpdateHeartbeatAsync(lease.SemaphoreName, lease.HolderId, metadata, ct),
            "renew",
            lease.SemaphoreName,
            cancellationToken);

    /// <summary>
    /// Releases the slot of a lease in the store, then gives the local permit back. Never throws. Called once
    /// for each lease, after its heartbeats have stopped.
    /// </summary>
    internal async Task ReleaseLeaseAsync(SemaphoreLease lease)
    {
        try
        {
            // Not cancelled by disposal of the factory: disposal releases the leases.
            await ExecuteWithRetryAsync(
                async ct =>
                {
                    await provider.ReleaseAsync(lease.SemaphoreName, lease.HolderId, ct).ConfigureAwait(false);
                    return true;
                },
                "release",
                lease.SemaphoreName,
                CancellationToken.None).ConfigureAwait(false);

            if (options.EnableDetailedLogging)
                logger.LogDebug("Released {SemaphoreName} for holder {HolderId}", lease.SemaphoreName, lease.HolderId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to release {SemaphoreName} for holder {HolderId}. The slot expires after {HeartbeatTimeout}",
                lease.SemaphoreName, lease.HolderId, options.HeartbeatTimeout);
        }
        finally
        {
            lock (leaseLock)
            {
                activeLeases.Remove(lease);
            }

            // After the release in the store, so that a local waiter that continues now finds the slot free.
            lease.LocalPermit.Release();
            localGate.Return(lease.SemaphoreName);
        }
    }

    internal void LogRenewalFailed(SemaphoreLease lease, Exception exception, bool lost)
    {
        if (lost)
            logger.LogWarning(exception, "Heartbeat for {SemaphoreName} failed, and the heartbeat timeout has passed", lease.SemaphoreName);
        else
            logger.LogWarning(exception, "Heartbeat for {SemaphoreName} failed. Trying again before the slot expires", lease.SemaphoreName);
    }

    internal void LogLeaseLost(SemaphoreLease lease, string reason) =>
        logger.LogWarning(
            "Lost {SemaphoreName} for holder {HolderId}: {Reason}",
            lease.SemaphoreName, lease.HolderId, reason);

    private async Task ReleaseQuietlyAsync(string semaphoreName, string holderId)
    {
        try
        {
            await provider.ReleaseAsync(semaphoreName, holderId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not release {SemaphoreName} for holder {HolderId} after a failed acquisition", semaphoreName, holderId);
        }
    }

    private async Task<T> ExecuteWithRetryAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        string operationName,
        string semaphoreName,
        CancellationToken cancellationToken)
    {
        int attempt = 0;
        while (true)
        {
            try
            {
                return await operation(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (attempt < options.MaxRetryAttempts)
            {
                attempt++;
                TimeSpan delay = BackoffDelay(attempt);

                if (options.EnableDetailedLogging)
                    logger.LogDebug(
                        ex,
                        "Attempt {Attempt} to {OperationName} {SemaphoreName} failed. Retrying in {Delay}ms",
                        attempt, operationName, semaphoreName, delay.TotalMilliseconds);

                await Task.Delay(delay, timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private TimeSpan BackoffDelay(int attempt)
    {
        // Exponential backoff with jitter: baseDelay * 2^(attempt-1) + random jitter, at most the max delay.
        double exponentialMs = options.RetryBaseDelay.TotalMilliseconds * Math.Pow(2, attempt - 1);
        double jitterMs = Random.Shared.NextDouble() * options.RetryBaseDelay.TotalMilliseconds;
        return TimeSpan.FromMilliseconds(Math.Min(exponentialMs + jitterMs, options.RetryMaxDelay.TotalMilliseconds));
    }

    private TimeSpan JitteredAcquisitionInterval() =>
        options.AcquisitionInterval * (1 + Random.Shared.NextDouble() * maxJitter);

    /// <summary>
    /// The time left of a wait, or <see langword="null"/> for an infinite wait.
    /// </summary>
    private TimeSpan? Remaining(TimeSpan timeout, long startedAt) =>
        timeout == Timeout.InfiniteTimeSpan ? null : timeout - timeProvider.GetElapsedTime(startedAt);

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(isDisposed, this);

    /// <summary>
    /// The machine name, with characters that a holder ID may not contain left out, and a random part.
    /// </summary>
    private static string DefaultHolderIdPrefix()
    {
        string machine = new([.. Environment.MachineName.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.').Take(64)]);
        string random = Guid.NewGuid().ToString("N")[..8];
        return machine.Length > 0 ? $"{machine}-{random}" : random;
    }
}
