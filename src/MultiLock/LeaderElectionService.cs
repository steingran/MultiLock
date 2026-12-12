using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MultiLock;

/// <summary>
/// Implementation of the leader election service that manages the election process and leadership lifecycle.
/// </summary>
/// <remarks>
/// <para>
/// This service implements both <see cref="IDisposable"/> and <see cref="IAsyncDisposable"/> for proper resource cleanup.
/// When disposing, the service waits for in-progress operations (heartbeats, election attempts, <see cref="StopAsync"/>,
/// <see cref="StartAsync"/>, <see cref="TryAcquireLeadershipAsync"/>, <see cref="ReleaseLeadershipAsync"/> and <see cref="StepDownAsync"/>)
/// to complete before releasing resources, preventing race conditions and ObjectDisposedException errors.
/// </para>
/// <para>
/// <strong>Disposal Best Practices:</strong>
/// <list type="bullet">
/// <item><description>Prefer using <c>await DisposeAsync()</c> when possible for proper async disposal.</description></item>
/// <item><description>The synchronous <c>Dispose()</c> method delegates to <c>DisposeAsync()</c> and blocks until completion.</description></item>
/// <item><description>Disposal is idempotent - calling Dispose/DisposeAsync multiple times is safe.</description></item>
/// <item><description>The service waits up to 10 seconds for in-progress operations to complete during disposal.</description></item>
/// <item><description><see cref="StopAsync"/> never throws <see cref="ObjectDisposedException"/>, even when it runs at the same time as disposal.</description></item>
/// </list>
/// </para>
/// <para>
/// <strong>Participating in the election:</strong>
/// When <see cref="LeaderElectionOptions.AutoStart"/> is <c>true</c>, <see cref="StartAsync"/> makes this instance
/// participate in the election: it tries to acquire leadership and keeps trying on the election interval, also after
/// leadership is lost or released. When <see cref="LeaderElectionOptions.AutoStart"/> is <c>false</c>,
/// <see cref="StartAsync"/> does not contact the provider and starts no timer. The application then calls
/// <see cref="TryAcquireLeadershipAsync"/> itself. When that call acquires leadership, the service sends heartbeats
/// to keep it. When leadership is later lost or released, the instance stays idle until the application calls
/// <see cref="TryAcquireLeadershipAsync"/> again. <see cref="StopAsync"/> and <see cref="StepDownAsync"/> end participation.
/// </para>
/// </remarks>
public sealed class LeaderElectionService : BackgroundService, ILeaderElectionService, IAsyncDisposable
{
    private readonly ILeaderElectionProvider provider;
    private readonly LeaderElectionOptions options;
    private readonly ILogger<LeaderElectionService> logger;
    private readonly TimeProvider timeProvider;
    private readonly SemaphoreSlim stateLock = new(1, 1);
    private readonly CancellationTokenSource cancellationTokenSource = new();
    private readonly Channel<LeadershipChangedEventArgs> broadcastChannel;
    private readonly List<Channel<LeadershipChangedEventArgs>> subscriberChannels = new();
    private readonly object subscriberLock = new();

    private LeadershipStatus currentStatus = LeadershipStatus.NoLeader();
    // Sends heartbeats while this instance is the leader, and tries to acquire leadership while it is not
    // and participates in the election. See LeaseTickAsync.
    private readonly LeaseLoop leaseLoop;
    private readonly Task broadcastTask;
    // 0 = not disposed, 1 = disposed. Set once with Interlocked so that only one caller runs the disposal body.
    private int disposeState;
    // The public operations in progress that use stateLock or other disposable resources.
    // DisposeAsync waits for them before it disposes those resources.
    private readonly OperationTracker operations = new();
    // True while this instance takes part in the election: it then retries acquisition on the election
    // interval, also after leadership is lost or released. Set by StartAsync when AutoStart is true and
    // cleared by StopAsync and StepDownAsync. Read and written only while stateLock is held.
    private bool participating;

    /// <summary>
    /// Initializes a new instance of the <see cref="LeaderElectionService"/> class.
    /// </summary>
    /// <param name="provider">The leader election provider.</param>
    /// <param name="options">The leader election options.</param>
    /// <param name="logger">The logger.</param>
    /// <remarks>The service uses the system clock (<see cref="TimeProvider.System"/>).</remarks>
    public LeaderElectionService(
        ILeaderElectionProvider provider,
        IOptions<LeaderElectionOptions> options,
        ILogger<LeaderElectionService> logger)
        : this(provider, options, logger, TimeProvider.System)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="LeaderElectionService"/> class that uses the given clock.
    /// </summary>
    /// <param name="provider">The leader election provider.</param>
    /// <param name="options">The leader election options.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="timeProvider">
    /// The clock for heartbeats, election attempts and timestamps. Give the provider the same clock, so that
    /// the service and the provider agree on when a lease expires. The dependency injection methods do this.
    /// </param>
    [ActivatorUtilitiesConstructor]
    public LeaderElectionService(
        ILeaderElectionProvider provider,
        IOptions<LeaderElectionOptions> options,
        ILogger<LeaderElectionService> logger,
        TimeProvider timeProvider)
    {
        this.provider = provider ?? throw new ArgumentNullException(nameof(provider));
        this.options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        this.timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

        this.options.Validate();

        if (this.options.LockTimeout < this.options.HeartbeatInterval * 2)
        {
            this.logger.LogWarning(
                "LockTimeout ({LockTimeout}) is less than 2 times HeartbeatInterval ({HeartbeatInterval}). " +
                "A single late heartbeat can let another participant take over from a healthy leader. " +
                "Set LockTimeout to at least 2 times HeartbeatInterval",
                this.options.LockTimeout, this.options.HeartbeatInterval);
        }

        ParticipantId = this.options.ParticipantId ?? Environment.MachineName + "-" + Guid.NewGuid().ToString("N")[..8];

        // Initialize broadcast channel for leadership change notifications
        // Using unbounded channel since leadership changes are rare and critical
        var channelOptions = new UnboundedChannelOptions
        {
            SingleWriter = true,  // Only UpdateStatusAsync writes to the channel
            SingleReader = true   // Single reader in broadcast loop
        };
        broadcastChannel = Channel.CreateUnbounded<LeadershipChangedEventArgs>(channelOptions);

        leaseLoop = new LeaseLoop(this.timeProvider, LeaseTickAsync, this.logger, cancellationTokenSource.Token);

        // Start the broadcast task and store reference for graceful shutdown
        broadcastTask = Task.Run(BroadcastEventsAsync);

        this.logger.LogInformation("Leader election service initialized for participant {ParticipantId} in group {ElectionGroup}",
            ParticipantId, this.options.ElectionGroup);
    }

    /// <summary>
    /// Gets the current leadership status of this instance.
    /// </summary>
    public LeadershipStatus CurrentStatus => currentStatus;

    /// <summary>
    /// Gets a value indicating whether this instance is currently the leader.
    /// </summary>
    public bool IsLeader => currentStatus.IsLeader;

    /// <summary>
    /// Gets the unique identifier of this participant in the election.
    /// </summary>
    public string ParticipantId { get; }

    /// <summary>
    /// Not used. The election is driven by <see cref="StartAsync"/> and the service's heartbeats and election attempts.
    /// </summary>
    /// <param name="stoppingToken">A token that is triggered when the service should stop.</param>
    /// <returns>A completed task.</returns>
    // BackgroundService.ExecuteAsync is abstract and must be implemented, but StartAsync is overridden
    // and does not call base.StartAsync, so this method is never reached via the hosted-service path.
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.CompletedTask;

    /// <summary>
    /// Starts the leader election process.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    /// <remarks>
    /// When <see cref="LeaderElectionOptions.AutoStart"/> is <c>true</c>, this instance starts to participate in the
    /// election: it tries to acquire leadership now and retries on the election interval. When it is <c>false</c>,
    /// this method does not contact the provider and starts no timer; call <see cref="TryAcquireLeadershipAsync"/>
    /// to take leadership.
    /// </remarks>
    public override async Task StartAsync(CancellationToken cancellationToken = default)
    {
        EnterOperationOrThrow();
        try
        {
            await stateLock.WaitAsync(cancellationToken);
            try
            {
                if (!options.AutoStart)
                {
                    logger.LogInformation(
                        "Leader election service for participant {ParticipantId} started with AutoStart disabled; call TryAcquireLeadershipAsync to acquire leadership",
                        ParticipantId);
                    return;
                }

                participating = true;

                if (leaseLoop.IsRunning)
                {
                    return; // Already started
                }

                logger.LogInformation("Starting leader election service for participant {ParticipantId}", ParticipantId);

                await StartElectionProcessAsync(cancellationToken);
            }
            finally
            {
                stateLock.Release();
            }
        }
        finally
        {
            ExitOperation();
        }
    }

    /// <summary>
    /// Stops the leader election process and releases leadership if currently held.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public override async Task StopAsync(CancellationToken cancellationToken = default)
    {
        // Register as an in-progress operation so that DisposeAsync waits for this method
        // before it disposes stateLock. If disposal has already started, the service is stopped.
        if (!TryEnterOperation())
        {
            return;
        }

        try
        {
            await stateLock.WaitAsync(cancellationToken);
            try
            {
                logger.LogInformation("Stopping leader election service for participant {ParticipantId}", ParticipantId);

                participating = false;

                // Release leadership if we have it BEFORE completing the broadcast channel
                // This ensures the leadership lost event is broadcast to subscribers
                if (currentStatus.IsLeader)
                {
                    try
                    {
                        await provider.ReleaseLeadershipAsync(options.ElectionGroup, ParticipantId, cancellationToken);
                        await UpdateStatusAsync(LeadershipStatus.NoLeader(), cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Failed to release leadership during shutdown");
                    }
                }

                // Complete the broadcast channel writer to signal no more events will be written
                // This allows the broadcast task to finish processing any pending events
                // Use TryComplete to avoid exception if already completed
                broadcastChannel.Writer.TryComplete();

                // Wait for the broadcast task to finish processing all pending events
                await broadcastTask.WaitAsync(cancellationToken);

                // Now cancel the token source to stop any remaining background tasks
                await cancellationTokenSource.CancelAsync();

                // Stop heartbeats and election attempts
                await leaseLoop.StopAsync().ConfigureAwait(false);
            }
            finally
            {
                stateLock.Release();
            }
        }
        catch (ObjectDisposedException) when (IsDisposed)
        {
            // DisposeAsync stopped waiting for this method (after its timeout) and disposed
            // stateLock or the cancellation token source. The service is stopped either way,
            // and shutdown must not throw.
        }
        finally
        {
            ExitOperation();
        }
    }

    /// <summary>
    /// Attempts to acquire leadership immediately.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>
    /// A task that represents the asynchronous operation. The task result contains a value indicating
    /// whether leadership was successfully acquired.
    /// </returns>
    /// <remarks>
    /// When leadership is acquired, the service sends heartbeats to keep it. This method does not make the
    /// instance participate in the election. When the attempt fails, the service retries on the election
    /// interval only if <see cref="StartAsync"/> started the election (<see cref="LeaderElectionOptions.AutoStart"/>
    /// is <c>true</c>); otherwise the instance stays idle until this method is called again.
    /// </remarks>
    public async Task<bool> TryAcquireLeadershipAsync(CancellationToken cancellationToken = default)
    {
        EnterOperationOrThrow();
        try
        {
            await stateLock.WaitAsync(cancellationToken);
            try
            {
                LeadershipAcquisitionResult result = await TryAcquireLeadershipOnDemandAsync(cancellationToken);
                return result.IsAcquired;
            }
            finally
            {
                stateLock.Release();
            }
        }
        finally
        {
            ExitOperation();
        }
    }

    /// <summary>
    /// Attempts to acquire leadership immediately and reports why the attempt did or did not succeed.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>
    /// A task that represents the asynchronous operation. The task result says whether this instance
    /// acquired leadership, another participant holds it, or the attempt failed with an error.
    /// </returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <remarks>
    /// Provider errors are returned as <see cref="LeadershipAcquisitionStatus.Failed"/> with the exception in
    /// <see cref="LeadershipAcquisitionResult.Error"/>. See <see cref="ILeaderElectionService.TryAcquireLeadershipWithResultAsync"/>.
    /// </remarks>
    public async Task<LeadershipAcquisitionResult> TryAcquireLeadershipWithResultAsync(CancellationToken cancellationToken = default)
    {
        EnterOperationOrThrow();
        try
        {
            await stateLock.WaitAsync(cancellationToken);
            try
            {
                LeadershipAcquisitionResult result = await TryAcquireLeadershipOnDemandAsync(cancellationToken);

                // The shared core path reports every exception as Failed, so that the bool method and the
                // lease loop keep swallowing errors. This method surfaces cancellation by the caller instead.
                if (result.Status == LeadershipAcquisitionStatus.Failed)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                return result;
            }
            finally
            {
                stateLock.Release();
            }
        }
        finally
        {
            ExitOperation();
        }
    }

    /// <summary>
    /// Releases leadership if currently held by this instance.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    /// <remarks>
    /// After the release, the service retries acquisition on the election interval only if this instance
    /// participates in the election (<see cref="LeaderElectionOptions.AutoStart"/> is <c>true</c> and
    /// <see cref="StartAsync"/> was called).
    /// </remarks>
    public async Task ReleaseLeadershipAsync(CancellationToken cancellationToken = default)
    {
        EnterOperationOrThrow();
        try
        {
            await stateLock.WaitAsync(cancellationToken);
            try
            {
                if (!currentStatus.IsLeader)
                {
                    return;
                }

                await provider.ReleaseLeadershipAsync(options.ElectionGroup, ParticipantId, cancellationToken);
                await UpdateStatusAsync(LeadershipStatus.NoLeader(), cancellationToken);

                // Stop the heartbeats. Election attempts start again if this instance participates.
                await RestartLeaseLoopAsync().ConfigureAwait(false);
            }
            finally
            {
                stateLock.Release();
            }
        }
        finally
        {
            ExitOperation();
        }
    }

    /// <summary>
    /// Releases leadership if currently held by this instance and stops taking part in the election.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public async Task StepDownAsync(CancellationToken cancellationToken = default)
    {
        EnterOperationOrThrow();
        try
        {
            await stateLock.WaitAsync(cancellationToken);
            try
            {
                // Clear this first, so that a later loss or release does not start election attempts again
                participating = false;

                if (currentStatus.IsLeader)
                {
                    await provider.ReleaseLeadershipAsync(options.ElectionGroup, ParticipantId, cancellationToken);
                    await UpdateStatusAsync(LeadershipStatus.NoLeader(), cancellationToken);
                }

                await leaseLoop.StopAsync().ConfigureAwait(false);

                logger.LogInformation("Participant {ParticipantId} stepped down from the election", ParticipantId);
            }
            finally
            {
                stateLock.Release();
            }
        }
        finally
        {
            ExitOperation();
        }
    }

    /// <summary>
    /// Gets information about the current leader.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>
    /// A task that represents the asynchronous operation. The task result contains information about
    /// the current leader, or null if no leader is currently elected.
    /// </returns>
    public async Task<LeaderInfo?> GetCurrentLeaderAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return await provider.GetCurrentLeaderAsync(options.ElectionGroup, cancellationToken);
    }

    /// <summary>
    /// Waits until this instance becomes the leader or the operation is cancelled.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public async Task WaitForLeadershipAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        // Subscribe before checking the current state, so that a change between the check
        // and the subscription is not missed (issue #165).
        Channel<LeadershipChangedEventArgs> subscriberChannel = RegisterSubscriber();
        try
        {
            // If already leader, return immediately
            if (currentStatus.IsLeader)
                return;

            // Wait for leadership acquisition event
            await foreach (LeadershipChangedEventArgs e in subscriberChannel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (e.BecameLeader)
                    return;
            }
        }
        finally
        {
            UnregisterSubscriber(subscriberChannel);
        }
    }

    /// <summary>
    /// Waits until a leader is elected (not necessarily this instance) or the operation is cancelled.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>
    /// A task that represents the asynchronous operation. The task result contains information about
    /// the elected leader.
    /// </returns>
    public async Task<LeaderInfo> WaitForLeaderAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        // Subscribe before checking the current state, so that a change between the check
        // and the subscription is not missed (issue #165).
        Channel<LeadershipChangedEventArgs> subscriberChannel = RegisterSubscriber();
        try
        {
            // Check if a leader is already elected
            LeaderInfo? currentLeader = await GetCurrentLeaderAsync(cancellationToken);
            if (currentLeader != null)
                return currentLeader;

            // Wait for any leadership change event that results in a leader being elected
            await foreach (LeadershipChangedEventArgs _ in subscriberChannel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                // After each event, check if a leader is now elected
                LeaderInfo? leader = await GetCurrentLeaderAsync(cancellationToken);
                if (leader != null)
                    return leader;
            }
        }
        finally
        {
            UnregisterSubscriber(subscriberChannel);
        }

        throw new OperationCanceledException(cancellationToken);
    }

    /// <summary>
    /// Releases all resources used by the <see cref="LeaderElectionService"/>.
    /// </summary>
    /// <remarks>
    /// The disposal is executed on a thread pool thread to avoid potential deadlocks in synchronization contexts.
    /// </remarks>
    public override void Dispose()
    {
        Task.Run(() => DisposeAsync().AsTask()).GetAwaiter().GetResult();
        base.Dispose();
    }

    /// <summary>
    /// Asynchronously releases all resources used by the <see cref="LeaderElectionService"/>.
    /// This method waits for in-progress operations (including heartbeats, election attempts and <see cref="StopAsync"/>)
    /// to complete before disposing resources.
    /// </summary>
    /// <returns>A ValueTask representing the asynchronous disposal operation.</returns>
    public async ValueTask DisposeAsync()
    {
        // Set disposal flag first so that only the first caller continues.
        if (Interlocked.Exchange(ref disposeState, 1) != 0)
            return;

        // Close the tracker so that no new operation enters. The task completes when the operations in
        // progress (StopAsync and the public methods that take stateLock) have exited.
        Task operationsDrained = operations.CloseAndWaitAsync();

        // Cancel the token source to signal shutdown
        await cancellationTokenSource.CancelAsync();

        // Stop the lease loop for good: an operation that is still in progress cannot start it again.
        Task loopStopped = leaseLoop.DisposeAsync().AsTask();

        // The wait is a guard against work that hangs, so it uses real time: a fake clock that nobody
        // moves on must not block disposal.
        TimeSpan maxWait = DisposeWaitTimeout;
        try
        {
            await Task.WhenAll(loopStopped, operationsDrained).WaitAsync(maxWait, TimeProvider.System).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            logger.LogWarning("Disposing LeaderElectionService with {ActiveOperations} active operations still running after {MaxWait}s timeout",
                operations.Active, maxWait.TotalSeconds);
        }

        // Now safe to dispose the lock and other resources
        stateLock.Dispose();
        cancellationTokenSource.Dispose();

        // Complete the broadcast channel to signal no more events will be written
        // Use TryComplete to avoid exception if already completed (e.g., by StopAsync)
        broadcastChannel.Writer.TryComplete();

        // Complete all subscriber channels
        lock (subscriberLock)
        {
            foreach (Channel<LeadershipChangedEventArgs> channel in subscriberChannels)
            {
                channel.Writer.TryComplete();
            }
            subscriberChannels.Clear();
        }

        try
        {
            provider.Dispose();
        }
        // Dispose should never throw, but we catch defensively to ensure cleanup completes
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Error disposing provider");
        }
    }

    /// <summary>
    /// How long <see cref="DisposeAsync"/> waits for in-progress operations before it disposes resources anyway.
    /// Internal so that tests can use a short timeout.
    /// </summary>
    internal TimeSpan DisposeWaitTimeout { get; set; } = TimeSpan.FromSeconds(10);

    private bool IsDisposed => Volatile.Read(ref disposeState) != 0;

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
    }

    /// <summary>
    /// The loop that sends heartbeats and makes election attempts. Internal so that tests can drive it with a fake clock.
    /// </summary>
    internal LeaseLoop LeaseLoop => leaseLoop;

    /// <summary>
    /// Registers an in-progress operation so that <see cref="DisposeAsync"/> waits for it
    /// before it disposes <see cref="stateLock"/> and other resources.
    /// </summary>
    /// <returns><c>true</c> if the operation may continue; <c>false</c> if the service is disposed.</returns>
    /// <remarks>Every successful call must be paired with <see cref="ExitOperation"/>.</remarks>
    private bool TryEnterOperation() => operations.TryEnter();

    private void EnterOperationOrThrow()
    {
        ObjectDisposedException.ThrowIf(!TryEnterOperation(), this);
    }

    private void ExitOperation() => operations.Exit();

    /// <summary>
    /// The delay until the next tick of the lease loop, derived from the state of this instance: the heartbeat
    /// interval while it is the leader, the election interval while it participates in the election, and
    /// <see langword="null"/> (no more ticks) otherwise. Must be called while holding <see cref="stateLock"/>.
    /// </summary>
    private TimeSpan? NextTickDelay()
    {
        if (currentStatus.IsLeader)
            return options.HeartbeatInterval;

        return participating ? options.ElectionInterval : null;
    }

    /// <summary>
    /// Starts the lease loop again with the delay that the current state asks for, or stops it when the state
    /// asks for no ticks. Must be called while holding <see cref="stateLock"/>, and never from the tick itself.
    /// </summary>
    private Task RestartLeaseLoopAsync() =>
        NextTickDelay() is { } delay ? leaseLoop.RestartAsync(delay) : leaseLoop.StopAsync();

    private async Task StartElectionProcessAsync(CancellationToken cancellationToken)
    {
        // Initial attempt to acquire leadership
        await TryAcquireLeadershipInternalAsync(cancellationToken);

        // Send heartbeats if the attempt acquired leadership, otherwise try again on the election interval
        await RestartLeaseLoopAsync().ConfigureAwait(false);
    }

    private async Task<bool> TryAcquireLeadershipInternalAsync(CancellationToken cancellationToken)
    {
        LeadershipAcquisitionResult result = await TryAcquireLeadershipCoreAsync(cancellationToken);
        return result.IsAcquired;
    }

    /// <summary>
    /// The acquisition attempt shared by the public methods <see cref="TryAcquireLeadershipAsync"/> and
    /// <see cref="TryAcquireLeadershipWithResultAsync"/>, so that both have the same side effects.
    /// Must be called while holding <see cref="stateLock"/>.
    /// </summary>
    private async Task<LeadershipAcquisitionResult> TryAcquireLeadershipOnDemandAsync(CancellationToken cancellationToken)
    {
        LeadershipAcquisitionResult result = await TryAcquireLeadershipCoreAsync(cancellationToken);

        if (result.IsAcquired)
        {
            // Send heartbeats, counted from this acquisition
            await leaseLoop.RestartAsync(options.HeartbeatInterval).ConfigureAwait(false);
        }
        else if (participating && !leaseLoop.IsRunning)
        {
            // Keep retrying only while this instance participates in the election.
            // Do not reset election attempts that are already running.
            await leaseLoop.RestartAsync(options.ElectionInterval).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>
    /// The single implementation of a leadership acquisition attempt, shared by both public acquire methods,
    /// the initial attempt in <see cref="StartElectionProcessAsync"/> and the election attempts of the lease loop.
    /// All side effects of a successful acquisition happen here. Must be called while holding <see cref="stateLock"/>.
    /// </summary>
    /// <remarks>
    /// Every exception, including cancellation, is logged and returned as <see cref="LeadershipAcquisitionStatus.Failed"/>.
    /// Callers that must not swallow cancellation check the token themselves.
    /// </remarks>
    private async Task<LeadershipAcquisitionResult> TryAcquireLeadershipCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            bool acquired = await provider.TryAcquireLeadershipAsync(
                options.ElectionGroup,
                ParticipantId,
                options.Metadata,
                options.LockTimeout,
                cancellationToken);

            if (acquired)
            {
                DateTimeOffset now = timeProvider.GetUtcNow();
                var leaderInfo = new LeaderInfo(
                    ParticipantId,
                    now,
                    now,
                    options.Metadata);

                await UpdateStatusAsync(LeadershipStatus.Leader(leaderInfo), cancellationToken);

                logger.LogInformation("Successfully acquired leadership for participant {ParticipantId}", ParticipantId);
                return LeadershipAcquisitionResult.Acquired(leaderInfo);
            }
            else
            {
                // Check current leader
                LeaderInfo? currentLeader = await provider.GetCurrentLeaderAsync(options.ElectionGroup, cancellationToken);
                await UpdateStatusAsync(LeadershipStatus.Follower(currentLeader), cancellationToken);

                logger.LogDebug("Failed to acquire leadership for participant {ParticipantId}. Current leader: {CurrentLeader}",
                    ParticipantId, currentLeader?.LeaderId ?? "None");
                return LeadershipAcquisitionResult.HeldByOther(currentLeader);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Error during leadership acquisition attempt for participant {ParticipantId}", ParticipantId);
            return LeadershipAcquisitionResult.Failed(ex);
        }
    }

    /// <summary>
    /// One tick of the lease loop: a heartbeat while this instance is the leader, or an election attempt
    /// while it participates in the election.
    /// </summary>
    /// <param name="cancellationToken">Cancelled when the loop is stopped or the service shuts down.</param>
    /// <returns>The delay until the next tick, or <see langword="null"/> to end the loop.</returns>
    private async Task<TimeSpan?> LeaseTickAsync(CancellationToken cancellationToken)
    {
        if (IsDisposed)
            return null;

        try
        {
            // Wait with the token of the loop. A caller that holds stateLock and stops or restarts the loop
            // cancels this wait, so the tick never runs for a schedule that has ended.
            await stateLock.WaitAsync(cancellationToken);
            try
            {
                // Double-check disposal state after acquiring lock
                if (IsDisposed)
                    return null;

                if (currentStatus.IsLeader)
                    await HeartbeatAsync(cancellationToken);
                else if (participating)
                    await TryAcquireLeadershipInternalAsync(cancellationToken);

                return NextTickDelay();
            }
            finally
            {
                stateLock.Release();
            }
        }
        catch (ObjectDisposedException)
        {
            // Expected during disposal - stateLock may be disposed
            return null;
        }
    }

    /// <summary>
    /// Renews leadership. When the provider reports that this instance is no longer the leader, the status
    /// changes to no leader, and the next tick of the lease loop follows from that.
    /// Must be called while holding <see cref="stateLock"/>.
    /// </summary>
    private async Task HeartbeatAsync(CancellationToken cancellationToken)
    {
        try
        {
            bool heartbeatSuccessful = await provider.UpdateHeartbeatAsync(
                options.ElectionGroup,
                ParticipantId,
                options.Metadata,
                cancellationToken);

            if (!heartbeatSuccessful)
            {
                // We lost leadership
                logger.LogWarning("Lost leadership for participant {ParticipantId}", ParticipantId);

                await UpdateStatusAsync(LeadershipStatus.NoLeader(), cancellationToken);
            }
            else if (options.EnableDetailedLogging)
            {
                logger.LogDebug("Heartbeat successful for leader {ParticipantId}", ParticipantId);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The loop was stopped; let it end
            throw;
        }
        catch (OperationCanceledException)
        {
            // A cancellation inside the provider - ignore, the next heartbeat tries again
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Error during heartbeat for participant {ParticipantId}", ParticipantId);
        }
    }

    private async Task UpdateStatusAsync(LeadershipStatus newStatus, CancellationToken cancellationToken)
    {
        LeadershipStatus previousStatus = currentStatus;
        currentStatus = newStatus;

        var eventArgs = new LeadershipChangedEventArgs(previousStatus, newStatus);

        // Write to broadcast channel for async enumerable consumers
        // Using TryWrite since we have an unbounded channel (should always succeed)
        if (!broadcastChannel.Writer.TryWrite(eventArgs))
        {
            logger.LogWarning("Failed to write leadership change event to broadcast channel. Channel may be completed.");
        }

        await Task.CompletedTask;
    }

    private async Task BroadcastEventsAsync()
    {
        // Read until the channel is completed (not until cancelled)
        // This ensures all pending events are broadcast during graceful shutdown
        // Note: ReadAllAsync() completes gracefully when the channel writer is completed
        await foreach (LeadershipChangedEventArgs eventArgs in broadcastChannel.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            // Broadcast to all subscriber channels
            lock (subscriberLock)
            {
                foreach (Channel<LeadershipChangedEventArgs> channel in subscriberChannels)
                {
                    // Use TryWrite to avoid blocking if a subscriber is slow
                    // With unbounded channels, this should always succeed unless the channel is completed
                    channel.Writer.TryWrite(eventArgs);
                }
            }
        }
    }

    /// <summary>
    /// Gets an async enumerable stream of all leadership change events.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the enumeration.</param>
    /// <returns>
    /// An async enumerable that yields leadership change events as they occur.
    /// The enumeration will continue until the service is disposed or the cancellation token is triggered.
    /// </returns>
    public IAsyncEnumerable<LeadershipChangedEventArgs> GetLeadershipChangesAsync(
        CancellationToken cancellationToken = default)
        => GetLeadershipChangesAsyncCore(eventTypes: null, cancellationToken, subscriberRegistered: null);

    /// <summary>
    /// Internal overload that signals when the subscriber is registered.
    /// Used by tests to avoid race conditions.
    /// </summary>
    internal IAsyncEnumerable<LeadershipChangedEventArgs> GetLeadershipChangesAsyncCore(
        CancellationToken cancellationToken,
        TaskCompletionSource? subscriberRegistered)
        => GetLeadershipChangesAsyncCore(eventTypes: null, cancellationToken, subscriberRegistered);

    /// <summary>
    /// Gets an async enumerable stream of filtered leadership change events.
    /// </summary>
    /// <param name="eventTypes">The types of events to include in the stream.</param>
    /// <param name="cancellationToken">A token to cancel the enumeration.</param>
    /// <returns>
    /// An async enumerable that yields filtered leadership change events as they occur.
    /// The enumeration will continue until the service is disposed or the cancellation token is triggered.
    /// </returns>
    public IAsyncEnumerable<LeadershipChangedEventArgs> GetLeadershipChangesAsync(
        LeadershipEventType eventTypes,
        CancellationToken cancellationToken = default)
        => GetLeadershipChangesAsyncCore(eventTypes, cancellationToken, subscriberRegistered: null);

    /// <summary>
    /// Internal overload for filtered events that signals when the subscriber is registered.
    /// Used by tests to avoid race conditions.
    /// </summary>
    internal IAsyncEnumerable<LeadershipChangedEventArgs> GetLeadershipChangesAsyncCore(
        LeadershipEventType eventTypes,
        CancellationToken cancellationToken,
        TaskCompletionSource? subscriberRegistered)
        => GetLeadershipChangesAsyncCore((LeadershipEventType?)eventTypes, cancellationToken, subscriberRegistered);

    /// <summary>
    /// Core implementation that handles both filtered and unfiltered event streams.
    /// </summary>
    private async IAsyncEnumerable<LeadershipChangedEventArgs> GetLeadershipChangesAsyncCore(
        LeadershipEventType? eventTypes,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        TaskCompletionSource? subscriberRegistered)
    {
        ThrowIfDisposed();

        Channel<LeadershipChangedEventArgs> subscriberChannel = RegisterSubscriber();

        // Signal that the subscriber is now registered
        subscriberRegistered?.TrySetResult();

        try
        {
            // Read from the subscriber channel
            await foreach (LeadershipChangedEventArgs eventArgs in subscriberChannel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                // If no filter specified, yield all events
                if (eventTypes is null)
                {
                    yield return eventArgs;
                    continue;
                }

                // Check if this event matches the requested event types
                bool shouldYield = ((eventTypes.Value & LeadershipEventType.Acquired) != 0 && eventArgs.BecameLeader) ||
                                   ((eventTypes.Value & LeadershipEventType.Lost) != 0 && eventArgs.LostLeadership) ||
                                   ((eventTypes.Value & LeadershipEventType.Changed) != 0);

                if (shouldYield)
                    yield return eventArgs;
            }
        }
        finally
        {
            UnregisterSubscriber(subscriberChannel);
        }
    }

    /// <summary>
    /// Creates a dedicated channel for a subscriber and registers it, so that it receives every
    /// leadership change event broadcast after this call returns.
    /// </summary>
    private Channel<LeadershipChangedEventArgs> RegisterSubscriber()
    {
        var subscriberChannel = Channel.CreateUnbounded<LeadershipChangedEventArgs>(new UnboundedChannelOptions
        {
            SingleWriter = true,
            SingleReader = true
        });

        lock (subscriberLock)
        {
            subscriberChannels.Add(subscriberChannel);
        }

        return subscriberChannel;
    }

    /// <summary>
    /// Unregisters and completes a subscriber channel created by <see cref="RegisterSubscriber"/>.
    /// </summary>
    private void UnregisterSubscriber(Channel<LeadershipChangedEventArgs> subscriberChannel)
    {
        lock (subscriberLock)
        {
            subscriberChannels.Remove(subscriberChannel);
        }
        subscriberChannel.Writer.TryComplete();
    }
}
