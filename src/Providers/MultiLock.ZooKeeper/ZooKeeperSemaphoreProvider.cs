using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiLock.Exceptions;
using org.apache.zookeeper;
using org.apache.zookeeper.data;
using ZooKeeperClient = org.apache.zookeeper.ZooKeeper;

namespace MultiLock.ZooKeeper;

/// <summary>
/// ZooKeeper implementation of the semaphore provider.
/// Uses ZooKeeper ephemeral sequential nodes for distributed counting semaphore.
/// </summary>
/// <remarks>
/// Expiry semantics differ from the other providers. A slot is held by an <em>ephemeral</em> znode
/// that lives as long as the holder's ZooKeeper session, so liveness is governed by the ZooKeeper
/// session timeout rather than by the <c>slotTimeout</c> heartbeat window: the <c>slotTimeout</c>
/// argument is not used to expire slots, and <see cref="GetCurrentCountAsync"/> counts live znodes
/// regardless of last-heartbeat age. A holder that stops calling <see cref="UpdateHeartbeatAsync"/>
/// but keeps its session alive therefore retains its slot until the session ends, at which point
/// ZooKeeper removes the ephemeral node automatically and frees the slot. If the session expires,
/// the slot is lost immediately; the next <see cref="UpdateHeartbeatAsync"/> call detects this
/// (its node no longer exists) and reports the slot as lost so the service re-acquires.
/// Tune the configured session timeout to match the desired failure-detection window.
/// <para>
/// The fencing token of a slot is the <c>czxid</c> of the holder's znode: the ZooKeeper
/// transaction ID of the create operation. ZooKeeper gives each change in the ensemble a larger
/// transaction ID, also after a leader election, so the tokens of one semaphore have gaps. The
/// <c>czxid</c> of a node does not change when heartbeats update the node. With <c>maxCount</c> = 1
/// a later acquisition always has a larger token. With a larger <c>maxCount</c>, two acquisitions
/// that overlap in time can complete in the opposite order of their tokens.
/// </para>
/// </remarks>
public sealed class ZooKeeperSemaphoreProvider : Watcher, IFencingTokenSemaphoreProvider, IAsyncDisposable
{
    private readonly ZooKeeperSemaphoreOptions options;
    private readonly ILogger<ZooKeeperSemaphoreProvider> logger;
    private readonly TimeProvider timeProvider;
    private readonly ZooKeeperRetry retry;
    private readonly SemaphoreSlim initializationLock = new(1, 1);
    private readonly Dictionary<string, Dictionary<string, string>> activeNodes = new();
    private readonly object nodeLock = new();
    private PeriodicTimer? cleanupTimer;
    private Task? cleanupTask;
    private volatile bool isInitialized;
    private volatile bool isDisposed;
    private volatile bool sessionExpired;
    private org.apache.zookeeper.ZooKeeper? zooKeeper;
    private TaskCompletionSource? connectionCompletionSource;

    /// <summary>
    /// Initializes a new instance of the <see cref="ZooKeeperSemaphoreProvider"/> class.
    /// </summary>
    /// <param name="options">The ZooKeeper options.</param>
    /// <param name="logger">The logger.</param>
    /// <remarks>The provider uses the system clock (<see cref="TimeProvider.System"/>).</remarks>
    public ZooKeeperSemaphoreProvider(
        IOptions<ZooKeeperSemaphoreOptions> options,
        ILogger<ZooKeeperSemaphoreProvider> logger)
        : this(options, logger, TimeProvider.System)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ZooKeeperSemaphoreProvider"/> class that uses the given clock.
    /// </summary>
    /// <param name="options">The provider options.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="timeProvider">
    /// The clock for lease timestamps and expiry. Give the service the same clock, so that the service and the
    /// provider agree on when a lease expires. The dependency injection methods do this.
    /// </param>
    [ActivatorUtilitiesConstructor]
    public ZooKeeperSemaphoreProvider(
        IOptions<ZooKeeperSemaphoreOptions> options,
        ILogger<ZooKeeperSemaphoreProvider> logger,
        TimeProvider timeProvider)
    {
        this.options = options.Value;
        this.logger = logger;
        this.timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

        this.options.Validate();
        retry = new ZooKeeperRetry(this.options.MaxRetries, this.options.RetryDelay, logger);
    }

    /// <inheritdoc />
    public async Task<bool> TryAcquireAsync(
        string semaphoreName,
        string holderId,
        int maxCount,
        IReadOnlyDictionary<string, string> metadata,
        TimeSpan slotTimeout,
        CancellationToken cancellationToken = default)
    {
        SemaphoreAcquireResult result = await TryAcquireWithFencingTokenAsync(
            semaphoreName, holderId, maxCount, metadata, slotTimeout, cancellationToken);
        return result.Acquired;
    }

    /// <inheritdoc />
    public async Task<SemaphoreAcquireResult> TryAcquireWithFencingTokenAsync(
        string semaphoreName,
        string holderId,
        int maxCount,
        IReadOnlyDictionary<string, string> metadata,
        TimeSpan slotTimeout,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateSemaphoreName(semaphoreName);
        ParameterValidation.ValidateHolderId(holderId);
        ParameterValidation.ValidateMaxCount(maxCount);
        ParameterValidation.ValidateMetadata(metadata);
        ParameterValidation.ValidateSlotTimeout(slotTimeout);
        await EnsureInitializedAsync(cancellationToken);

        try
        {
            string semaphorePath = GetSemaphorePath(semaphoreName);

            // Check if we already have a node for this semaphore/holder
            string? existingPath = GetExistingNode(semaphoreName, holderId);

            if (existingPath != null)
            {
                Stat? stat = await retry.ExecuteAsync(() => zooKeeper!.existsAsync(existingPath), cancellationToken);
                if (stat != null)
                {
                    // Already holding a slot
                    logger.LogDebug("Holder {HolderId} already has a slot in semaphore {SemaphoreName}",
                        holderId, semaphoreName);
                    // A renewal keeps the token of the slot: the czxid of a node does not change.
                    return SemaphoreAcquireResult.Success(stat.getCzxid());
                }
                // Node doesn't exist anymore, remove from tracking
                RemoveNode(semaphoreName, holderId);
            }

            string? createdPath = await RetryOnMissingParentAsync(async () =>
            {
                await EnsurePathExistsAsync(semaphorePath, cancellationToken);
                ChildrenResult current = await retry.ExecuteAsync(() => zooKeeper!.getChildrenAsync(semaphorePath), cancellationToken);
                if (current.Children.Count >= maxCount)
                    return null;

                return await CreateHolderNodeAsync(semaphorePath, holderId, metadata, cancellationToken);
            }, cancellationToken);
            if (createdPath == null)
                return SemaphoreAcquireResult.NotAcquired;
            AddNode(semaphoreName, holderId, createdPath);

            // Verify we're within the limit (race condition check)
            ChildrenResult children;
            try
            {
                // Do not cancel from here on: the node is new, and a cancel would leave a slot that the
                // caller does not know it holds.
                children = await retry.ExecuteAsync(() => zooKeeper!.getChildrenAsync(semaphorePath), CancellationToken.None);
            }
            catch (KeeperException.NoNodeException)
            {
                RemoveNode(semaphoreName, holderId);
                return SemaphoreAcquireResult.NotAcquired;
            }
            // Order by the ZooKeeper-assigned sequence suffix, NOT the full node name: names are
            // "{holderId}-{guid}-{seq}", so a lexicographic sort is dominated by the holder ID and does
            // not reflect creation order. Sorting by name would let a later creator whose ID sorts
            // before an established holder's rank itself within maxCount and be admitted, pushing
            // the live holder count past the limit. Sequence order makes the position check match
            // actual acquisition order so exactly the first maxCount creators keep their slots.
            List<string> sortedChildren = ZooKeeperSequentialNode.OrderByCreation(children.Children);
            string createdNodeName = createdPath[(createdPath.LastIndexOf('/') + 1)..];
            int position = sortedChildren.IndexOf(createdNodeName);

            // position == -1 means the node was already deleted (e.g., session expired between
            // create and the children refresh); treat it the same as being over the limit.
            if (position < 0 || position >= maxCount)
            {
                // We're over the limit or the node disappeared - release our slot
                RemoveNode(semaphoreName, holderId);
                await DeleteHolderAsync(zooKeeper!, createdPath);
                logger.LogDebug("Semaphore {SemaphoreName} became full during acquisition (position={Position}), releasing slot",
                    semaphoreName, position);
                return SemaphoreAcquireResult.NotAcquired;
            }

            // The fencing token is the transaction ID of the create operation of our node.
            Stat? createdStat = await retry.ExecuteAsync(() => zooKeeper!.existsAsync(createdPath), CancellationToken.None);
            if (createdStat == null)
            {
                // The node was deleted after the position check (the session ended): the slot is not held.
                RemoveNode(semaphoreName, holderId);
                await DeleteEmptyParentAsync(zooKeeper!, semaphorePath);
                logger.LogDebug("Holder node for {HolderId} in semaphore {SemaphoreName} disappeared during acquisition",
                    holderId, semaphoreName);
                return SemaphoreAcquireResult.NotAcquired;
            }

            logger.LogInformation("Holder {HolderId} acquired slot in semaphore {SemaphoreName} (position {Position}/{MaxCount})",
                holderId, semaphoreName, position + 1, maxCount);
            return SemaphoreAcquireResult.Success(createdStat.getCzxid());
        }
        catch (KeeperException.SessionExpiredException ex)
        {
            HandleSessionExpired(ex, "acquiring slot", holderId, semaphoreName);
            throw new SemaphoreProviderException("ZooKeeper session expired", ex);
        }
        catch (Exception ex) when (ex is not (SemaphoreException or OperationCanceledException))
        {
            logger.LogError(ex, "Error acquiring slot for holder {HolderId} in semaphore {SemaphoreName}",
                holderId, semaphoreName);
            throw new SemaphoreProviderException("Failed to acquire semaphore slot", ex);
        }
    }

    /// <inheritdoc />
    public async Task ReleaseAsync(
        string semaphoreName,
        string holderId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateSemaphoreName(semaphoreName);
        ParameterValidation.ValidateHolderId(holderId);
        await EnsureInitializedAsync(cancellationToken);

        try
        {
            string? nodePath = RemoveNode(semaphoreName, holderId);
            if (nodePath == null)
            {
                logger.LogWarning("No active node found for holder {HolderId} in semaphore {SemaphoreName}",
                    holderId, semaphoreName);
                return;
            }

            await DeleteHolderAsync(zooKeeper!, nodePath);
            logger.LogInformation("Holder {HolderId} released slot in semaphore {SemaphoreName}",
                holderId, semaphoreName);
        }
        catch (KeeperException.SessionExpiredException ex)
        {
            HandleSessionExpired(ex, "releasing slot", holderId, semaphoreName);
            throw new SemaphoreProviderException("ZooKeeper session expired", ex);
        }
        catch (Exception ex) when (ex is not (SemaphoreException or OperationCanceledException))
        {
            logger.LogError(ex, "Error releasing slot for holder {HolderId} in semaphore {SemaphoreName}",
                holderId, semaphoreName);
            throw new SemaphoreProviderException("Failed to release semaphore slot", ex);
        }
    }

    /// <inheritdoc />
    public async Task<bool> UpdateHeartbeatAsync(
        string semaphoreName,
        string holderId,
        IReadOnlyDictionary<string, string> metadata,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateSemaphoreName(semaphoreName);
        ParameterValidation.ValidateHolderId(holderId);
        ParameterValidation.ValidateMetadata(metadata);
        await EnsureInitializedAsync(cancellationToken);

        try
        {
            string? nodePath = GetExistingNode(semaphoreName, holderId);
            if (nodePath == null)
                return false;

            // Retry the read and the write together: when the connection is lost after the write, the
            // write may have been applied, so a retry of only the write would fail on the version and
            // report the slot as lost.
            bool updated = await retry.ExecuteAsync(async () =>
            {
                DataResult? result = await zooKeeper!.getDataAsync(nodePath);
                if (result?.Data == null)
                    return false;

                HolderData? existingData = JsonSerializer.Deserialize<HolderData>(Encoding.UTF8.GetString(result.Data));
                if (existingData?.HolderId != holderId)
                    return false;

                existingData.LastHeartbeat = timeProvider.GetUtcNow();
                existingData.Metadata = new Dictionary<string, string>(metadata);

                string json = JsonSerializer.Serialize(existingData);
                byte[] data = Encoding.UTF8.GetBytes(json);
                await zooKeeper.setDataAsync(nodePath, data, result.Stat.getVersion());
                return true;
            }, cancellationToken);
            if (!updated)
                return false;

            logger.LogDebug("Updated heartbeat for holder {HolderId} in semaphore {SemaphoreName}",
                holderId, semaphoreName);
            return true;
        }
        catch (KeeperException.SessionExpiredException ex)
        {
            HandleSessionExpired(ex, "updating heartbeat", holderId, semaphoreName);
            return false;
        }
        catch (Exception ex) when (ex is KeeperException.NoNodeException or KeeperException.BadVersionException)
        {
            // The node was removed (e.g. session lapsed and the ephemeral node was reaped, or it was
            // deleted out of band) or updated concurrently: the slot is lost. Drop stale tracking and
            // report the heartbeat as failed so the service re-acquires, per the provider contract.
            RemoveNode(semaphoreName, holderId);
            logger.LogWarning("Heartbeat for holder {HolderId} in semaphore {SemaphoreName} found no live node - slot lost",
                holderId, semaphoreName);
            return false;
        }
        catch (Exception ex) when (ex is not (SemaphoreException or OperationCanceledException))
        {
            logger.LogError(ex, "Error updating heartbeat for holder {HolderId} in semaphore {SemaphoreName}",
                holderId, semaphoreName);
            throw new SemaphoreProviderException("Failed to update heartbeat", ex);
        }
    }

    /// <inheritdoc />
    public async Task<int> GetCurrentCountAsync(
        string semaphoreName,
        TimeSpan slotTimeout,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateSemaphoreName(semaphoreName);
        await EnsureInitializedAsync(cancellationToken);

        try
        {
            // ZooKeeper ephemeral nodes are automatically deleted when the session expires,
            // so counting children gives the live holder count without additional filtering.
            string semaphorePath = GetSemaphorePath(semaphoreName);
            Stat? pathStat = await retry.ExecuteAsync(() => zooKeeper!.existsAsync(semaphorePath), cancellationToken);
            return pathStat?.getNumChildren() ?? 0;
        }
        catch (KeeperException.SessionExpiredException ex)
        {
            logger.LogWarning(ex, "ZooKeeper session expired while getting count for semaphore {SemaphoreName}",
                semaphoreName);
            sessionExpired = true;
            isInitialized = false;
            throw new SemaphoreProviderException("ZooKeeper session expired", ex);
        }
        catch (Exception ex) when (ex is not (SemaphoreException or OperationCanceledException))
        {
            logger.LogError(ex, "Error getting count for semaphore {SemaphoreName}", semaphoreName);
            throw new SemaphoreProviderException("Failed to get semaphore count", ex);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SemaphoreHolder>> GetHoldersAsync(
        string semaphoreName,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateSemaphoreName(semaphoreName);
        await EnsureInitializedAsync(cancellationToken);

        try
        {
            string semaphorePath = GetSemaphorePath(semaphoreName);
            IReadOnlyList<HolderNode> nodes = await ReadHolderNodesAsync(semaphorePath, cancellationToken);
            var holders = new List<SemaphoreHolder>(nodes.Count);
            foreach (HolderNode node in nodes)
            {
                holders.Add(new SemaphoreHolder(
                    node.Data.HolderId,
                    node.Data.AcquiredAt,
                    node.Data.LastHeartbeat,
                    node.Data.Metadata)
                {
                    FencingToken = node.Czxid
                });
            }

            return holders;
        }
        catch (KeeperException.NoNodeException)
        {
            return [];
        }
        catch (KeeperException.SessionExpiredException ex)
        {
            logger.LogWarning(ex, "ZooKeeper session expired while getting holders for semaphore {SemaphoreName}",
                semaphoreName);
            sessionExpired = true;
            isInitialized = false;
            throw new SemaphoreProviderException("ZooKeeper session expired", ex);
        }
        catch (Exception ex) when (ex is not (SemaphoreException or OperationCanceledException))
        {
            logger.LogError(ex, "Error getting holders for semaphore {SemaphoreName}", semaphoreName);
            throw new SemaphoreProviderException("Failed to get semaphore holders", ex);
        }
    }

    /// <inheritdoc />
    public async Task<bool> IsHoldingAsync(
        string semaphoreName,
        string holderId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateSemaphoreName(semaphoreName);
        ParameterValidation.ValidateHolderId(holderId);
        await EnsureInitializedAsync(cancellationToken);

        // A node that this instance created and that still exists is a holder in the store too, so
        // the answer of the fast path is the same as the answer of the store.
        string? nodePath = GetExistingNode(semaphoreName, holderId);
        try
        {
            if (nodePath != null)
            {
                Stat? stat = await retry.ExecuteAsync(() => zooKeeper!.existsAsync(nodePath), cancellationToken);
                if (stat != null)
                    return true;
            }

            // Look in the store, so that every instance gives the same answer, also for a holder that
            // another process or another provider instance created. A holder is a child node of the
            // semaphore, the same rule that GetHoldersAsync and GetCurrentCountAsync use.
            string semaphorePath = GetSemaphorePath(semaphoreName);
            IReadOnlyList<HolderNode> nodes = await ReadHolderNodesAsync(semaphorePath, cancellationToken);
            return nodes.Any(node => node.Data.HolderId == holderId);
        }
        catch (KeeperException.NoNodeException)
        {
            // The semaphore has no parent node, so it has no holders.
            return false;
        }
        catch (KeeperException.SessionExpiredException ex)
        {
            HandleSessionExpired(ex, "checking holding status", holderId, semaphoreName);
            // The session of this instance ended, so a node that this instance created is gone: the
            // holder does not hold a slot. This instance cannot tell about a holder of another session.
            if (nodePath != null)
                return false;
            throw new SemaphoreProviderException("ZooKeeper session expired", ex);
        }
        catch (Exception ex) when (ex is not (SemaphoreException or OperationCanceledException))
        {
            logger.LogError(ex, "Error checking if holder {HolderId} is holding semaphore {SemaphoreName}",
                holderId, semaphoreName);
            throw new SemaphoreProviderException("Failed to check holding status", ex);
        }
    }

    /// <inheritdoc />
    public async Task<bool> HealthCheckAsync(CancellationToken cancellationToken = default)
    {
        if (isDisposed)
            return false;

        try
        {
            await EnsureInitializedAsync(cancellationToken);
            org.apache.zookeeper.ZooKeeper.States? state = zooKeeper?.getState();
            return state == org.apache.zookeeper.ZooKeeper.States.CONNECTED;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Health check failed for ZooKeeper semaphore provider");
            return false;
        }
    }

    /// <summary>
    /// Asynchronously disposes the ZooKeeper semaphore provider and releases all resources.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (isDisposed)
            return;

        isDisposed = true;
        cleanupTimer?.Dispose();
        if (cleanupTask != null)
            await cleanupTask.ConfigureAwait(false);

        if (zooKeeper != null)
        {
            // Release before closing the session so even the last client can remove its parents.
            if (zooKeeper.getState() == ZooKeeperClient.States.CONNECTED)
            {
                string[] paths;
                lock (nodeLock)
                    paths = activeNodes.Values.SelectMany(nodes => nodes.Values).ToArray();

                ZooKeeperClient client = zooKeeper;
                // No retries here: dispose must not wait, and the session cleanup removes what is left.
                await DeleteHoldersAsync(
                    paths,
                    path => DeleteHolderAsync(path, holder => client.deleteAsync(holder), parent => DeleteEmptyParentAsync(client, parent)),
                    logger).ConfigureAwait(false);
            }

            try
            {
                await zooKeeper.closeAsync();
            }
            catch (Exception ex) when (ex is not SystemException)
            {
                logger.LogWarning(ex, "Error closing ZooKeeper connection during disposal");
            }
        }

        initializationLock.Dispose();
    }

    /// <summary>
    /// Synchronously disposes the ZooKeeper semaphore provider.
    /// </summary>
    /// <remarks>
    /// Prefer <see cref="DisposeAsync"/> in async contexts. This synchronous path blocks the
    /// calling thread and should not be used when a synchronization context is active.
    /// </remarks>
    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <inheritdoc />
    public override Task process(WatchedEvent @event)
    {
        logger.LogDebug("ZooKeeper event received: {EventType} for path {Path}", @event.get_Type(), @event.getPath());

        if (@event.get_Type() != Event.EventType.None)
            return Task.CompletedTask;

        Event.KeeperState state = @event.getState();
        switch (state)
        {
            case Event.KeeperState.Expired:
                logger.LogWarning("ZooKeeper session expired, marking for reconnection");
                sessionExpired = true;
                isInitialized = false;
                lock (nodeLock)
                {
                    activeNodes.Clear();
                }
                break;
            case Event.KeeperState.Disconnected:
                logger.LogWarning("ZooKeeper connection lost");
                break;
            case Event.KeeperState.SyncConnected:
                logger.LogInformation("ZooKeeper connection established/restored");
                connectionCompletionSource?.TrySetResult();
                break;
        }

        return Task.CompletedTask;
    }

    private void ThrowIfDisposed()
    {
        if (!isDisposed) return;
        throw new ObjectDisposedException(nameof(ZooKeeperSemaphoreProvider));
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (isInitialized && !sessionExpired)
            return;

        await initializationLock.WaitAsync(cancellationToken);
        try
        {
            if (isInitialized && !sessionExpired)
                return;

            if (sessionExpired && zooKeeper != null)
            {
                try
                {
                    await zooKeeper.closeAsync();
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Error closing expired ZooKeeper session");
                }
                zooKeeper = null;
                sessionExpired = false;
            }

            string connectionString = options.ConnectionString;
            int sessionTimeout = (int)options.SessionTimeout.TotalMilliseconds;

            connectionCompletionSource = new TaskCompletionSource();
            zooKeeper = new org.apache.zookeeper.ZooKeeper(connectionString, sessionTimeout, this);

            if (zooKeeper.getState() == org.apache.zookeeper.ZooKeeper.States.CONNECTED)
                connectionCompletionSource.TrySetResult();

            TimeSpan connectionTimeout = options.ConnectionTimeout;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            // The connect timeout waits for the network, not for lease time, so it uses real time and
            // not the injected TimeProvider.
            timeoutCts.CancelAfter(connectionTimeout);

            try
            {
                // WaitAsync links the TaskCompletionSource to the timeout/caller token so that
                // cancellation actually propagates; awaiting the Task directly never cancels.
                await connectionCompletionSource.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.Token.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                // Close the ZooKeeper instance that was created but never connected, so that
                // its background socket/watcher threads are not leaked.
                var leakedZk = zooKeeper;
                zooKeeper = null;
                if (leakedZk != null)
                {
                    try
                    {
                        await leakedZk.closeAsync();
                    }
                    catch (Exception closeEx)
                    {
                        logger.LogWarning(closeEx, "Error closing ZooKeeper instance after connection timeout");
                    }
                }
                throw new SemaphoreProviderException("Failed to connect to ZooKeeper within timeout");
            }
            finally
            {
                connectionCompletionSource = null;
            }

            if (options.AutoCreateRootPath)
                await EnsurePathExistsAsync(options.RootPath, cancellationToken);

            isInitialized = true;
            if (cleanupTimer == null && options.RootPath != "/" && !isDisposed)
            {
                cleanupTimer = new PeriodicTimer(TimeSpan.FromMinutes(1), timeProvider);
                // Run the sweep on the thread pool, not on the thread of the ZooKeeper client that
                // completes the connect, and start it only after the first interval, so that it does
                // not compete with the first operations of a new provider.
                PeriodicTimer timer = cleanupTimer;
                cleanupTask = Task.Run(() => SweepEmptyParentsAsync(timer));
            }
            logger.LogInformation("ZooKeeper connection established to {ConnectionString}", options.ConnectionString);
        }
        finally
        {
            initializationLock.Release();
        }
    }

    internal static async Task<string?> RetryOnMissingParentAsync(
        Func<Task<string?>> tryCreate, CancellationToken cancellationToken)
    {
        // Another client can remove the empty parent before either the count or the create.
        // Under sustained contention let the caller retry instead of blocking TryAcquire forever.
        for (int attempt = 0; attempt < 5; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await tryCreate();
            }
            catch (KeeperException.NoNodeException)
            {
                // Repeat the whole admission check against the new parent.
            }
        }
        return null;
    }

    // A delete that is retried after a connection loss throws NoNodeException when the lost request
    // deleted the node; DeleteHolderAsync accepts that.
    // The delete is not canceled: a holder that stays would hold its slot until the session ends.
    private Task DeleteHolderAsync(ZooKeeperClient client, string path) =>
        DeleteHolderAsync(
            path,
            holder => retry.ExecuteAsync(() => client.deleteAsync(holder), CancellationToken.None),
            parent => DeleteEmptyParentAsync(client, parent));

    private Task DeleteEmptyParentAsync(ZooKeeperClient client, string path) =>
        DeleteEmptyParentAsync(path, parent => client.existsAsync(parent), client.deleteAsync, logger);

    // Deletes the holder node and then the parent of the holder, if the parent is empty.
    internal static async Task DeleteHolderAsync(string path, Func<string, Task> delete, Func<string, Task> deleteEmptyParent)
    {
        try
        {
            await delete(path).ConfigureAwait(false);
        }
        catch (KeeperException.NoNodeException)
        {
            // The session may already have lost this holder.
        }
        await deleteEmptyParent(path[..path.LastIndexOf('/')]).ConfigureAwait(false);
    }

    internal static async Task DeleteEmptyParentAsync(
        string path, Func<string, Task<Stat?>> exists, Func<string, int, Task> delete, ILogger logger)
    {
        try
        {
            Stat? stat = await exists(path).ConfigureAwait(false);
            await TryDeleteParentAsync(path, stat, delete).ConfigureAwait(false);
        }
        catch (KeeperException ex)
        {
            // A failed cleanup must not turn a successful release into a failure.
            logger.LogWarning(ex, "Could not remove empty ZooKeeper semaphore parent {Path}", path);
        }
    }

    // Deletes the holders of this provider at dispose. The session cleanup removes the holders that remain
    // after an error.
    internal static async Task DeleteHoldersAsync(IEnumerable<string> paths, Func<string, Task> deleteHolder, ILogger logger)
    {
        try
        {
            foreach (string path in paths)
                await deleteHolder(path).ConfigureAwait(false);
        }
        catch (KeeperException ex)
        {
            logger.LogWarning(ex, "Leaving remaining ZooKeeper holders to session cleanup");
        }
    }

    internal static async Task TryDeleteParentAsync(string path, Stat? stat, Func<string, int, Task> delete)
    {
        if (stat == null || stat.getNumChildren() != 0 || stat.getEphemeralOwner() != 0 || stat.getDataLength() != 0)
            return;

        try
        {
            await delete(path, stat.getVersion()).ConfigureAwait(false);
        }
        catch (KeeperException ex) when (ex is KeeperException.NotEmptyException
            or KeeperException.NoNodeException or KeeperException.BadVersionException)
        {
            // ZooKeeper checks for children atomically with the delete. Another client won.
        }
    }

    // Expiry can happen after the entire holder process has gone away. Check the dedicated
    // semaphore root once in each interval, independent of this client's active nodes.
    private async Task SweepEmptyParentsAsync(PeriodicTimer timer)
    {
        while (!isDisposed && await timer.WaitForNextTickAsync().ConfigureAwait(false))
        {
            ZooKeeperClient? client = zooKeeper;
            if (isDisposed || client == null || !isInitialized || sessionExpired)
                continue;

            await SweepOnceAsync(
                options.RootPath,
                async root => (await client.getChildrenAsync(root).ConfigureAwait(false)).Children,
                () => isDisposed || sessionExpired || client != zooKeeper,
                parent => DeleteEmptyParentAsync(client, parent),
                logger).ConfigureAwait(false);
        }
    }

    // One pass of the sweep: removes the empty parents directly under the root. A failure is logged and
    // the next pass tries again.
    internal static async Task SweepOnceAsync(
        string rootPath,
        Func<string, Task<List<string>>> getChildren,
        Func<bool> shouldStop,
        Func<string, Task> deleteEmptyParent,
        ILogger logger)
    {
        try
        {
            foreach (string name in await getChildren(rootPath).ConfigureAwait(false))
            {
                if (shouldStop())
                    break;
                await deleteEmptyParent($"{rootPath}/{name}").ConfigureAwait(false);
            }
        }
        catch (KeeperException.NoNodeException)
        {
            // The root may be provisioned separately.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not scan ZooKeeper semaphore root {RootPath}", rootPath);
        }
    }

    private async Task EnsurePathExistsAsync(string path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(path) || path == "/")
            return;

        Stat? stat = await retry.ExecuteAsync(() => zooKeeper!.existsAsync(path), cancellationToken);
        if (stat != null)
            return;

        string parentPath = path[..path.LastIndexOf('/')];
        if (!string.IsNullOrEmpty(parentPath) && parentPath != "/")
            await EnsurePathExistsAsync(parentPath, cancellationToken);

        try
        {
            // A retried create of a node that the lost request created throws NodeExistsException.
            await retry.ExecuteAsync(
                () => zooKeeper!.createAsync(path, [], ZooDefs.Ids.OPEN_ACL_UNSAFE, CreateMode.PERSISTENT),
                cancellationToken);
            logger.LogDebug("Created ZooKeeper path: {Path}", path);
        }
        catch (KeeperException.NodeExistsException)
        {
            // Path was created by another process, ignore
        }
    }

    private async Task<string> CreateHolderNodeAsync(
        string semaphorePath,
        string holderId,
        IReadOnlyDictionary<string, string> metadata,
        CancellationToken cancellationToken)
    {
        var holderData = new HolderData
        {
            HolderId = holderId,
            AcquiredAt = timeProvider.GetUtcNow(),
            LastHeartbeat = timeProvider.GetUtcNow(),
            Metadata = new Dictionary<string, string>(metadata)
        };

        string json = JsonSerializer.Serialize(holderData);
        byte[] data = Encoding.UTF8.GetBytes(json);

        // Recreating the parent resets its sequence. A stale path must never refer to a new slot.
        // The GUID also lets a create that is retried after a connection loss find the node that the
        // lost request created, instead of creating a second one.
        string prefix = $"{holderId}-{Guid.NewGuid():N}-";
        return await retry.CreateSequentialAsync(
            semaphorePath,
            prefix,
            path => zooKeeper!.createAsync(path, data, ZooDefs.Ids.OPEN_ACL_UNSAFE, CreateMode.EPHEMERAL_SEQUENTIAL),
            async parent => (await zooKeeper!.getChildrenAsync(parent)).Children);
    }

    // Reads the holder nodes of a semaphore: every child node of the semaphore parent. Throws
    // NoNodeException when the parent does not exist.
    private Task<IReadOnlyList<HolderNode>> ReadHolderNodesAsync(string semaphorePath, CancellationToken cancellationToken) =>
        ReadHolderNodesAsync(
            semaphorePath,
            path => retry.ExecuteAsync(async () => (await zooKeeper!.getChildrenAsync(path)).Children, cancellationToken),
            async path =>
            {
                DataResult result = await retry.ExecuteAsync(() => zooKeeper!.getDataAsync(path), cancellationToken);
                return (result.Data, result.Stat);
            });

    // Lists the children of the semaphore parent and reads the data of each. A node that is deleted
    // between the list and the read (the holder released, or its session ended) is not a holder.
    internal static async Task<IReadOnlyList<HolderNode>> ReadHolderNodesAsync(
        string semaphorePath,
        Func<string, Task<List<string>>> getChildren,
        Func<string, Task<(byte[] Data, Stat Stat)>> getData)
    {
        List<string> children = await getChildren(semaphorePath).ConfigureAwait(false);
        var nodes = new List<HolderNode>(children.Count);
        foreach (string child in children)
        {
            (byte[] Data, Stat Stat) result;
            try
            {
                result = await getData($"{semaphorePath}/{child}").ConfigureAwait(false);
            }
            catch (KeeperException.NoNodeException)
            {
                continue;
            }

            HolderData? holderData = JsonSerializer.Deserialize<HolderData>(Encoding.UTF8.GetString(result.Data));
            if (holderData != null)
                nodes.Add(new HolderNode(holderData, result.Stat.getCzxid()));
        }

        return nodes;
    }

    private string GetSemaphorePath(string semaphoreName)
    {
        return $"{options.RootPath}/{semaphoreName}";
    }

    private string? GetExistingNode(string semaphoreName, string holderId)
    {
        lock (nodeLock)
        {
            if (activeNodes.TryGetValue(semaphoreName, out Dictionary<string, string>? holderNodes))
                if (holderNodes.TryGetValue(holderId, out string? nodePath))
                    return nodePath;
            return null;
        }
    }

    private void AddNode(string semaphoreName, string holderId, string nodePath)
    {
        lock (nodeLock)
        {
            if (!activeNodes.TryGetValue(semaphoreName, out Dictionary<string, string>? holderNodes))
            {
                holderNodes = new Dictionary<string, string>();
                activeNodes[semaphoreName] = holderNodes;
            }
            holderNodes[holderId] = nodePath;
        }
    }

    private string? RemoveNode(string semaphoreName, string holderId)
    {
        lock (nodeLock)
        {
            if (!activeNodes.TryGetValue(semaphoreName, out Dictionary<string, string>? holderNodes))
                return null;
            if (!holderNodes.Remove(holderId, out string? nodePath))
                return null;
            if (holderNodes.Count == 0)
                activeNodes.Remove(semaphoreName);
            return nodePath;
        }
    }

    private void HandleSessionExpired(KeeperException.SessionExpiredException ex, string operation, string holderId, string semaphoreName)
    {
        logger.LogWarning(ex, "ZooKeeper session expired while {Operation} for holder {HolderId} in semaphore {SemaphoreName}",
            operation, holderId, semaphoreName);
        sessionExpired = true;
        isInitialized = false;
        lock (nodeLock)
        {
            // Session expiry invalidates ALL ephemeral nodes, not just those for the given semaphore.
            activeNodes.Clear();
        }
    }

    /// <summary>
    /// A holder node of a semaphore: the holder data and the <c>czxid</c> of the node.
    /// </summary>
    internal sealed record HolderNode(HolderData Data, long Czxid);

    /// <summary>
    /// Internal class to represent holder data stored in ZooKeeper.
    /// </summary>
    internal sealed class HolderData
    {
        public string HolderId { get; init; } = string.Empty;
        public DateTimeOffset AcquiredAt { get; init; }
        public DateTimeOffset LastHeartbeat { get; set; }
        public Dictionary<string, string> Metadata { get; set; } = new();
    }
}

