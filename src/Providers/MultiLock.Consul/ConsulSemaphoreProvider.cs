using System.Text;
using System.Text.Json;
using Consul;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiLock.Exceptions;

namespace MultiLock.Consul;

/// <summary>
/// Consul implementation of the semaphore provider.
/// Uses Consul sessions and key-value store for distributed semaphore coordination.
/// </summary>
/// <remarks>
/// Each holder writes its own session-bound key, so acquisition is bounded <em>optimistically</em>
/// rather than via a single atomic compare-and-set: a strongly consistent pre-check is followed by
/// the acquire and a strongly consistent post-check. The caller keeps the slot only if its key is
/// among the first <c>maxCount</c> keys of the semaphore by <c>CreateIndex</c>; otherwise it rolls
/// back (destroys the session, which deletes the key). This never grants more than <c>maxCount</c>
/// slots under consistent reads. Contention alone cannot make every caller roll back: when many
/// callers race for a free semaphore, the caller with the oldest key keeps its slot, unless that
/// caller fails for another reason (for example, it is canceled or its session becomes invalid).
/// Callers that roll back retry on their normal acquisition interval.
/// All count reads use <see cref="ConsistencyMode.Consistent"/>; correctness depends on that
/// consistency guarantee, on a token that can read every key under the semaphore prefix (Consul
/// leaves out the keys that an ACL token cannot read), and on all callers of one semaphore using
/// the same <c>maxCount</c> (each caller checks only its own <c>maxCount</c>).
/// <para>
/// Until a caller that lost the race has deleted its key, <see cref="GetCurrentCountAsync"/>,
/// <see cref="GetHoldersAsync"/> and <see cref="IsHoldingAsync"/> include that key, so for a short
/// time they can report more than <c>maxCount</c> holders. These methods are not given
/// <c>maxCount</c> and do not rank the keys, so they report every key that exists.
/// </para>
/// <para>
/// The fencing token of a slot is the Raft index of the write that acquired the holder key (the
/// <c>ModifyIndex</c> of the key immediately after the acquire). Consul gives each write in the
/// datacenter a larger index, so the tokens of one semaphore have gaps. The provider reads the
/// index one time, when it acquires the slot, and keeps it in memory: later heartbeats change the
/// <c>ModifyIndex</c> of the key but not the token. With <c>maxCount</c> = 1 a later acquisition
/// always has a larger token. With a larger <c>maxCount</c>, two acquisitions that overlap in time
/// can complete in the opposite order of their tokens. <see cref="GetHoldersAsync"/> does not
/// report tokens, because the index of the acquire is not stored in the key.
/// </para>
/// </remarks>
public sealed class ConsulSemaphoreProvider : IFencingTokenSemaphoreProvider, IAsyncDisposable
{
    private readonly ConsulSemaphoreOptions options;
    private readonly ILogger<ConsulSemaphoreProvider> logger;
    private readonly TimeProvider timeProvider;
    private readonly ConsulClient consulClient;
    private readonly Dictionary<string, Dictionary<string, string>> activeSessions = new();
    // The fencing token of each session in activeSessions, by session ID. Guarded by sessionLock.
    private readonly Dictionary<string, long> sessionFencingTokens = new();
    private readonly object sessionLock = new();
    // One gate per semaphore and holder that is in use. It serializes the acquires and releases of a holder
    // within this provider. An entry exists only while a caller holds or waits for it, because callers such as
    // SemaphoreFactory use a new holder ID for each acquisition. Guarded by holderGatesLock.
    private readonly Dictionary<(string SemaphoreName, string HolderId), HolderGate> holderGates = new();
    private readonly object holderGatesLock = new();
    private volatile bool isDisposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="ConsulSemaphoreProvider"/> class.
    /// </summary>
    /// <param name="options">The Consul options.</param>
    /// <param name="logger">The logger.</param>
    /// <remarks>The provider uses the system clock (<see cref="TimeProvider.System"/>).</remarks>
    public ConsulSemaphoreProvider(
        IOptions<ConsulSemaphoreOptions> options,
        ILogger<ConsulSemaphoreProvider> logger)
        : this(options, logger, TimeProvider.System)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ConsulSemaphoreProvider"/> class that uses the given clock.
    /// </summary>
    /// <param name="options">The provider options.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="timeProvider">
    /// The clock for lease timestamps and expiry. Give the service the same clock, so that the service and the
    /// provider agree on when a lease expires. The dependency injection methods do this.
    /// </param>
    [ActivatorUtilitiesConstructor]
    public ConsulSemaphoreProvider(
        IOptions<ConsulSemaphoreOptions> options,
        ILogger<ConsulSemaphoreProvider> logger,
        TimeProvider timeProvider)
    {
        this.options = options.Value;
        this.logger = logger;
        this.timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

        this.options.Validate();

        var consulConfig = new ConsulClientConfiguration
        {
            Address = new Uri(this.options.Address)
        };

        if (!string.IsNullOrEmpty(this.options.Datacenter))
            consulConfig.Datacenter = this.options.Datacenter;

        if (!string.IsNullOrEmpty(this.options.Token))
            consulConfig.Token = this.options.Token;

        consulClient = new ConsulClient(consulConfig);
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

        // Acquires of one holder in one semaphore run one at a time in this provider, so that an acquire
        // that completes late cannot register its session over the session of a newer acquire.
        HolderGate gate = await EnterHolderGateAsync(semaphoreName, holderId, cancellationToken);
        try
        {
            return await TryAcquireUnderGateAsync(semaphoreName, holderId, maxCount, metadata, slotTimeout, cancellationToken);
        }
        finally
        {
            ExitHolderGate(semaphoreName, holderId, gate);
        }
    }

    private async Task<SemaphoreAcquireResult> TryAcquireUnderGateAsync(
        string semaphoreName,
        string holderId,
        int maxCount,
        IReadOnlyDictionary<string, string> metadata,
        TimeSpan slotTimeout,
        CancellationToken cancellationToken)
    {
        try
        {
            // Check if we already have a session for this holder
            string? existingSessionId = GetExistingSession(semaphoreName, holderId);
            if (existingSessionId != null)
            {
                // Renew the session, but only treat this as a successful renewal if the holder key
                // still exists. The session can outlive its key (e.g. the key was deleted out of
                // band), in which case the slot is genuinely lost and we must re-acquire rather than
                // falsely report success. Session.Renew THROWS SessionExpiredException (rather than
                // returning a null response) when the session no longer exists, so treat that the
                // same as a failed renewal and fall through to the re-acquire path below.
                bool renewed = false;
                try
                {
                    WriteResult<SessionEntry>? renewResult = await consulClient.Session.Renew(existingSessionId, cancellationToken);
                    renewed = renewResult.Response != null
                        && await UpdateHolderKeyAsync(semaphoreName, holderId, existingSessionId, metadata, cancellationToken);
                }
                catch (SessionExpiredException ex)
                {
                    logger.LogWarning(ex, "Consul session {SessionId} for holder {HolderId} in semaphore {SemaphoreName} has expired",
                        existingSessionId, holderId, semaphoreName);
                }

                if (renewed)
                {
                    logger.LogInformation("Renewed slot for holder {HolderId} in semaphore {SemaphoreName}",
                        holderId, semaphoreName);
                    // A renewal keeps the token of the slot.
                    return SemaphoreAcquireResult.Success(GetFencingToken(existingSessionId));
                }

                // Renewal failed or the slot was lost: drop the stale session before re-acquiring so
                // it does not linger and consume capacity until its TTL expires.
                RemoveSession(semaphoreName, holderId, existingSessionId);
                try
                {
                    await consulClient.Session.Destroy(existingSessionId, cancellationToken);
                }
                catch (Exception destroyEx) when (destroyEx is not OperationCanceledException)
                {
                    logger.LogDebug(destroyEx,
                        "Failed to destroy stale session {SessionId} for holder {HolderId} before re-acquire",
                        existingSessionId, holderId);
                }
            }

            // Pre-check: fast-fail before spending a session creation round-trip. This is only an
            // optimisation hint; correctness is enforced by the post-acquisition check below, which
            // (like this one) reads with strong consistency so the count reflects committed state.
            int currentCount = await GetCurrentCountAsync(semaphoreName, slotTimeout, cancellationToken);
            if (currentCount >= maxCount)
            {
                logger.LogDebug("Failed to acquire slot for holder {HolderId} in semaphore {SemaphoreName} - full ({CurrentCount}/{MaxCount})",
                    holderId, semaphoreName, currentCount, maxCount);
                return SemaphoreAcquireResult.NotAcquired;
            }

            // Create a session for this holder.
            // Track it locally so we can destroy it on any failure path before AddSession commits it.
            string sessionId = await CreateSessionAsync(holderId, cancellationToken);
            bool sessionRegistered = false;

            try
            {
                string holderKey = GetHolderKey(semaphoreName, holderId);

                var holderData = new HolderData
                {
                    HolderId = holderId,
                    AcquiredAt = timeProvider.GetUtcNow(),
                    LastHeartbeat = timeProvider.GetUtcNow(),
                    Metadata = new Dictionary<string, string>(metadata),
                    SessionId = sessionId
                };

                string json = JsonSerializer.Serialize(holderData);
                byte[] value = Encoding.UTF8.GetBytes(json);

                var kvPair = new KVPair(holderKey)
                {
                    Value = value,
                    Session = sessionId
                };

                WriteResult<bool>? acquireResult = await consulClient.KV.Acquire(kvPair, cancellationToken);

                if (!acquireResult.Response)
                {
                    logger.LogDebug("Failed to acquire slot for holder {HolderId} in semaphore {SemaphoreName}",
                        holderId, semaphoreName);
                    return SemaphoreAcquireResult.NotAcquired;
                }

                // Post-acquisition check: multiple callers may have passed the pre-check at the same
                // time and written their keys. Each caller keeps its slot only if its key is among
                // the first maxCount keys by CreateIndex; the others roll back by destroying their
                // session, which deletes their holder key (SessionBehavior.Delete). Contention alone
                // therefore cannot make a burst of contenders for a free semaphore all roll back:
                // the oldest contender keeps its slot. The same strongly consistent listing gives the fencing token: the
                // ModifyIndex of our key is the Raft index of the acquire above, because no other
                // write has changed the key since (the first heartbeat comes after this method returns).
                var queryOptions = new QueryOptions { Consistency = ConsistencyMode.Consistent };
                QueryResult<KVPair[]>? postList = await consulClient.KV.List(
                    GetSemaphorePrefix(semaphoreName), queryOptions, cancellationToken);
                KVPair[] holderKeys = postList.Response ?? [];

                KVPair? ownKey = Array.Find(holderKeys, kv => kv.Key == holderKey && kv.Session == sessionId);
                if (ownKey == null)
                {
                    // The key is gone or another session holds it: the session was invalidated
                    // between the acquire and this check, so the slot is not held.
                    logger.LogDebug(
                        "Rolled back slot for holder {HolderId} in semaphore {SemaphoreName} - holder key lost after acquire",
                        holderId, semaphoreName);
                    return SemaphoreAcquireResult.NotAcquired;
                }

                if (!IsAmongFirstKeys(holderKeys, ownKey, maxCount))
                {
                    logger.LogDebug(
                        "Rolled back slot for holder {HolderId} in semaphore {SemaphoreName} - at least {MaxCount} older holder keys exist",
                        holderId, semaphoreName, maxCount);
                    return SemaphoreAcquireResult.NotAcquired;
                }

                long fencingToken = checked((long)ownKey.ModifyIndex);

                // Disposal destroys only the sessions that are registered when it starts, so a session
                // cannot be registered after that; the finally block below destroys it instead.
                if (!TryAddSession(semaphoreName, holderId, sessionId, fencingToken))
                    throw new ObjectDisposedException(nameof(ConsulSemaphoreProvider));
                sessionRegistered = true;
                logger.LogInformation("Acquired slot for holder {HolderId} in semaphore {SemaphoreName}",
                    holderId, semaphoreName);
                return SemaphoreAcquireResult.Success(fencingToken);
            }
            finally
            {
                // Destroy the Consul session if we didn't successfully register it locally.
                // This prevents orphaned sessions when an exception occurs between CreateSession
                // and AddSession, or when we decide to roll back (Acquire returned false, key lost,
                // or the key is not among the first maxCount keys).
                if (!sessionRegistered)
                {
                    try
                    {
                        await consulClient.Session.Destroy(sessionId, CancellationToken.None);
                    }
                    catch (Exception cleanupEx)
                    {
                        logger.LogWarning(cleanupEx,
                            "Failed to destroy orphaned Consul session {SessionId} for holder {HolderId}",
                            sessionId, holderId);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not SemaphoreException and not OperationCanceledException and not ObjectDisposedException)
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

        // A release runs through the gate of the holder, so it cannot destroy a session while an acquire
        // renews it and reads its fencing token.
        HolderGate gate = await EnterHolderGateAsync(semaphoreName, holderId, cancellationToken);
        try
        {
            await ReleaseUnderGateAsync(semaphoreName, holderId, cancellationToken);
        }
        finally
        {
            ExitHolderGate(semaphoreName, holderId, gate);
        }
    }

    private async Task ReleaseUnderGateAsync(string semaphoreName, string holderId, CancellationToken cancellationToken)
    {
        try
        {
            // Look up without removing first: if Destroy fails the local mapping is preserved,
            // so a subsequent ReleaseAsync call can retry.
            string? sessionId = GetExistingSession(semaphoreName, holderId);
            if (sessionId == null)
            {
                logger.LogDebug("No active session found for holder {HolderId} in semaphore {SemaphoreName}",
                    holderId, semaphoreName);
                return;
            }

            await consulClient.Session.Destroy(sessionId, cancellationToken);
            // Only remove from local state after a successful Destroy.
            RemoveSession(semaphoreName, holderId, sessionId);
            logger.LogInformation("Released slot for holder {HolderId} in semaphore {SemaphoreName}",
                holderId, semaphoreName);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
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

        try
        {
            string? sessionId = GetExistingSession(semaphoreName, holderId);
            if (sessionId == null)
            {
                logger.LogWarning("Heartbeat update failed for holder {HolderId} in semaphore {SemaphoreName} - not a holder",
                    holderId, semaphoreName);
                return false;
            }

            // Session.Renew THROWS SessionExpiredException (rather than returning a null response)
            // when the session no longer exists, e.g. after a network partition longer than the TTL.
            // It must be reported as a failed heartbeat (false), not as a provider error: an
            // exception here would be retried and logged by the service while it keeps believing it
            // holds a slot it has permanently lost.
            WriteResult<SessionEntry>? renewResult;
            try
            {
                renewResult = await consulClient.Session.Renew(sessionId, cancellationToken);
            }
            catch (SessionExpiredException ex)
            {
                RemoveSession(semaphoreName, holderId, sessionId);
                logger.LogWarning(ex, "Consul session {SessionId} for holder {HolderId} in semaphore {SemaphoreName} has expired - slot lost",
                    sessionId, holderId, semaphoreName);
                return false;
            }

            if (renewResult.Response == null)
            {
                RemoveSession(semaphoreName, holderId, sessionId);
                return false;
            }

            // If the holder key has been reaped the slot is lost even though the session renewed;
            // drop local tracking and report the heartbeat as failed so the service re-acquires.
            if (!await UpdateHolderKeyAsync(semaphoreName, holderId, sessionId, metadata, cancellationToken))
            {
                RemoveSession(semaphoreName, holderId, sessionId);
                logger.LogWarning("Heartbeat update for holder {HolderId} in semaphore {SemaphoreName} found no holder key - slot lost",
                    holderId, semaphoreName);
                return false;
            }

            logger.LogDebug("Updated heartbeat for holder {HolderId} in semaphore {SemaphoreName}",
                holderId, semaphoreName);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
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

        try
        {
            // Consul session TTL governs expiry, so listing active KV entries gives the live count.
            // Use a strongly consistent read (not the default, which may serve a stale follower
            // response): the acquire path relies on this count for its pre/post capacity checks, so
            // an under-count from a stale replica could let the holder count exceed maxCount.
            string prefix = GetSemaphorePrefix(semaphoreName);
            var queryOptions = new QueryOptions { Consistency = ConsistencyMode.Consistent };
            QueryResult<KVPair[]>? listResult = await consulClient.KV.List(prefix, queryOptions, cancellationToken);
            return listResult.Response?.Length ?? 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error getting current count for semaphore {SemaphoreName}", semaphoreName);
            throw new SemaphoreProviderException("Failed to get current count", ex);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SemaphoreHolder>> GetHoldersAsync(
        string semaphoreName,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateSemaphoreName(semaphoreName);

        try
        {
            string prefix = GetSemaphorePrefix(semaphoreName);
            QueryResult<KVPair[]>? listResult = await consulClient.KV.List(prefix, cancellationToken);

            if (listResult.Response == null)
                return [];

            var holders = new List<SemaphoreHolder>();
            foreach (KVPair kvPair in listResult.Response)
            {
                if (kvPair.Value == null) continue;
                HolderData? holderData = JsonSerializer.Deserialize<HolderData>(Encoding.UTF8.GetString(kvPair.Value));
                if (holderData != null)
                    holders.Add(new SemaphoreHolder(holderData.HolderId, holderData.AcquiredAt, holderData.LastHeartbeat, holderData.Metadata));
                else
                    logger.LogWarning("Skipping holder key {Key} in semaphore {SemaphoreName} - data could not be deserialized",
                        kvPair.Key, semaphoreName);
            }
            return holders;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error getting holders for semaphore {SemaphoreName}", semaphoreName);
            throw new SemaphoreProviderException("Failed to get holders", ex);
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

        try
        {
            string holderKey = GetHolderKey(semaphoreName, holderId);
            QueryResult<KVPair>? getResult = await consulClient.KV.Get(holderKey, cancellationToken);
            return getResult.Response?.Value != null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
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
            QueryResult<Dictionary<string, Dictionary<string, dynamic>>>? result = await consulClient.Agent.Self(cancellationToken);
            return result.StatusCode == System.Net.HttpStatusCode.OK;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Health check failed for Consul semaphore provider");
            return false;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (isDisposed) return;
        isDisposed = true;

        var sessionsToDestroy = new List<string>();
        lock (sessionLock)
        {
            foreach (Dictionary<string, string> holderSessions in activeSessions.Values)
                sessionsToDestroy.AddRange(holderSessions.Values);
            activeSessions.Clear();
            sessionFencingTokens.Clear();
        }

        foreach (string sessionId in sessionsToDestroy)
        {
            try
            {
                await consulClient.Session.Destroy(sessionId);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Error destroying session {SessionId} during disposal", sessionId);
            }
        }

        consulClient.Dispose();
    }

    /// <inheritdoc />
    /// <remarks>
    /// Prefer <see cref="DisposeAsync"/> in async contexts. This synchronous path blocks the
    /// calling thread and should not be used when a synchronization context is active.
    /// </remarks>
    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <summary>
    /// Gets the number of gates in use. For tests.
    /// </summary>
    internal int HolderGateCount
    {
        get
        {
            lock (holderGatesLock)
                return holderGates.Count;
        }
    }

    /// <summary>
    /// Waits for the gate of a holder in a semaphore. Each successful call must be followed by one call to
    /// <see cref="ExitHolderGate"/>. Checks again that the provider is not disposed once the gate is held,
    /// because disposal may have started while the caller waited.
    /// </summary>
    private async Task<HolderGate> EnterHolderGateAsync(string semaphoreName, string holderId, CancellationToken cancellationToken)
    {
        (string, string) key = (semaphoreName, holderId);
        HolderGate? gate;
        lock (holderGatesLock)
        {
            if (!holderGates.TryGetValue(key, out gate))
            {
                gate = new HolderGate();
                holderGates[key] = gate;
            }

            gate.References++;
        }

        try
        {
            await gate.Semaphore.WaitAsync(cancellationToken);
        }
        catch
        {
            ReturnHolderGate(key, gate);
            throw;
        }

        if (isDisposed)
        {
            ExitHolderGate(semaphoreName, holderId, gate);
            throw new ObjectDisposedException(nameof(ConsulSemaphoreProvider));
        }

        return gate;
    }

    private void ExitHolderGate(string semaphoreName, string holderId, HolderGate gate)
    {
        gate.Semaphore.Release();
        ReturnHolderGate((semaphoreName, holderId), gate);
    }

    private void ReturnHolderGate((string, string) key, HolderGate gate)
    {
        lock (holderGatesLock)
        {
            gate.References--;
            if (gate.References > 0)
                return;

            // No caller waits on the semaphore or holds it, because each of them holds a reference.
            holderGates.Remove(key);
            gate.Semaphore.Dispose();
        }
    }

    private void ThrowIfDisposed()
    {
        if (!isDisposed) return;
        throw new ObjectDisposedException(nameof(ConsulSemaphoreProvider));
    }

    private async Task<string> CreateSessionAsync(string holderId, CancellationToken cancellationToken)
    {
        var sessionEntry = new SessionEntry
        {
            Name = $"semaphore-{holderId}",
            TTL = options.SessionTtl,
            LockDelay = options.SessionLockDelay,
            Behavior = SessionBehavior.Delete
        };

        WriteResult<string>? createResult = await consulClient.Session.Create(sessionEntry, cancellationToken);
        if (string.IsNullOrEmpty(createResult?.Response))
            throw new SemaphoreProviderException("Failed to create Consul session: empty session ID returned.");
        return createResult.Response;
    }

    /// <summary>
    /// Refreshes the holder key's heartbeat and metadata.
    /// </summary>
    /// <returns>
    /// <c>true</c> if the holder key still exists (and the heartbeat was refreshed);
    /// <c>false</c> if the key no longer exists or is not locked by <paramref name="sessionId"/>, meaning the
    /// slot has been lost.
    /// </returns>
    private async Task<bool> UpdateHolderKeyAsync(
        string semaphoreName,
        string holderId,
        string sessionId,
        IReadOnlyDictionary<string, string> metadata,
        CancellationToken cancellationToken)
    {
        string holderKey = GetHolderKey(semaphoreName, holderId);
        QueryResult<KVPair>? getResult = await consulClient.KV.Get(holderKey, cancellationToken);

        if (getResult.Response?.Value == null)
            return false;

        // The key can exist without belonging to this session: it was deleted and then written again by another
        // session or without a session. Such a key is not our slot, and it is in a different place in the order
        // of the keys, so the slot is lost.
        if (getResult.Response.Session != sessionId)
        {
            logger.LogWarning(
                "Holder key {HolderKey} in semaphore {SemaphoreName} is not locked by session {SessionId}; treating the slot as lost",
                holderKey, semaphoreName, sessionId);
            return false;
        }

        HolderData? existingData = JsonSerializer.Deserialize<HolderData>(Encoding.UTF8.GetString(getResult.Response.Value));
        if (existingData == null)
        {
            logger.LogWarning(
                "Holder key {HolderKey} in semaphore {SemaphoreName} contained data that could not be deserialized; treating the slot as lost",
                holderKey, semaphoreName);
            return false;
        }

        existingData.LastHeartbeat = timeProvider.GetUtcNow();
        existingData.Metadata = new Dictionary<string, string>(metadata);

        string json = JsonSerializer.Serialize(existingData);
        byte[] value = Encoding.UTF8.GetBytes(json);

        var kvPair = new KVPair(holderKey)
        {
            Value = value,
            Session = sessionId,
            ModifyIndex = getResult.Response.ModifyIndex
        };

        WriteResult<bool> casResult = await consulClient.KV.CAS(kvPair, cancellationToken);
        if (casResult.Response)
            return true;

        logger.LogDebug("CAS heartbeat update for holder {HolderId} in semaphore {SemaphoreName} was rejected (concurrent modification)", holderId, semaphoreName);

        // A rejected CAS means the key changed after the read. A concurrent refresh by this holder
        // still means the holder is alive, but the key can also have been deleted and written again
        // by another session, so read it again and check the owner.
        var queryOptions = new QueryOptions { Consistency = ConsistencyMode.Consistent };
        QueryResult<KVPair>? reread = await consulClient.KV.Get(holderKey, queryOptions, cancellationToken);
        return reread.Response?.Value != null && reread.Response.Session == sessionId;
    }

    /// <summary>
    /// Tells whether a holder key is among the first <paramref name="maxCount"/> keys of a semaphore.
    /// </summary>
    /// <param name="holderKeys">All keys of the semaphore, from one strongly consistent listing.</param>
    /// <param name="ownKey">The key of the caller, from the same listing.</param>
    /// <param name="maxCount">The capacity that the caller asked for.</param>
    /// <returns>
    /// <c>true</c> if fewer than <paramref name="maxCount"/> keys come before <paramref name="ownKey"/>.
    /// </returns>
    /// <remarks>
    /// Keys are ordered by <c>CreateIndex</c>, and by key name if two indexes are equal, so the order is
    /// total. A heartbeat changes the <c>ModifyIndex</c> of a key but not its <c>CreateIndex</c>, so a holder
    /// keeps its place. Every key counts, also a key that has no session, because a key that is not counted
    /// could later be acquired with its old <c>CreateIndex</c> and come before holders that already have a slot.
    /// <para>
    /// This keeps the semaphore safe: a key that comes before ours was created before our acquire, so it
    /// was in our listing if it still exists. Of any set of callers that keep a slot at the same time, the
    /// one with the newest key saw all the others in its listing, so the set has at most
    /// <paramref name="maxCount"/> members.
    /// </para>
    /// </remarks>
    internal static bool IsAmongFirstKeys(IReadOnlyCollection<KVPair> holderKeys, KVPair ownKey, int maxCount)
    {
        int olderKeys = 0;
        foreach (KVPair kv in holderKeys)
        {
            bool isOlder = kv.CreateIndex < ownKey.CreateIndex
                || (kv.CreateIndex == ownKey.CreateIndex && string.CompareOrdinal(kv.Key, ownKey.Key) < 0);
            if (isOlder)
                olderKeys++;
        }

        return olderKeys < maxCount;
    }

    private string GetSemaphorePrefix(string semaphoreName)
    {
        return $"{options.KeyPrefix}/{semaphoreName}/";
    }

    private string GetHolderKey(string semaphoreName, string holderId)
    {
        return $"{options.KeyPrefix}/{semaphoreName}/{holderId}";
    }

    private string? GetExistingSession(string semaphoreName, string holderId)
    {
        lock (sessionLock)
        {
            if (activeSessions.TryGetValue(semaphoreName, out Dictionary<string, string>? holderSessions))
                if (holderSessions.TryGetValue(holderId, out string? sessionId))
                    return sessionId;
            return null;
        }
    }

    private long? GetFencingToken(string sessionId)
    {
        lock (sessionLock)
        {
            return sessionFencingTokens.TryGetValue(sessionId, out long token) ? token : null;
        }
    }

    /// <summary>
    /// Registers the session of a holder, unless disposal has started.
    /// </summary>
    /// <returns><c>false</c> if the provider is disposed; the caller must then destroy the session.</returns>
    internal bool TryAddSession(string semaphoreName, string holderId, string sessionId, long fencingToken)
    {
        lock (sessionLock)
        {
            // DisposeAsync sets isDisposed before it takes this lock to collect the sessions, so a session
            // that is registered here is either collected by disposal or not registered at all.
            if (isDisposed)
                return false;

            sessionFencingTokens[sessionId] = fencingToken;
            if (!activeSessions.TryGetValue(semaphoreName, out Dictionary<string, string>? holderSessions))
            {
                holderSessions = new Dictionary<string, string>();
                activeSessions[semaphoreName] = holderSessions;
            }
            holderSessions[holderId] = sessionId;
            return true;
        }
    }

    /// <summary>
    /// Stops tracking the session of a holder, but only if it is still <paramref name="expectedSessionId"/>:
    /// a call that overlaps with another call for the same holder must not remove a newer session.
    /// </summary>
    private string? RemoveSession(string semaphoreName, string holderId, string expectedSessionId)
    {
        lock (sessionLock)
        {
            if (!activeSessions.TryGetValue(semaphoreName, out Dictionary<string, string>? holderSessions))
                return null;
            if (!holderSessions.TryGetValue(holderId, out string? sessionId) || sessionId != expectedSessionId)
                return null;
            holderSessions.Remove(holderId);
            sessionFencingTokens.Remove(sessionId);
            if (holderSessions.Count == 0)
                activeSessions.Remove(semaphoreName);
            return sessionId;
        }
    }

    /// <summary>
    /// The gate of a holder in a semaphore, with the number of callers that hold it or wait for it.
    /// </summary>
    private sealed class HolderGate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public int References { get; set; }
    }

    /// <summary>
    /// Internal class to represent holder data stored in Consul.
    /// </summary>
    private sealed class HolderData
    {
        public string HolderId { get; init; } = string.Empty;
        public DateTimeOffset AcquiredAt { get; init; }
        public DateTimeOffset LastHeartbeat { get; set; }
        public Dictionary<string, string> Metadata { get; set; } = new();
        public string SessionId { get; init; } = string.Empty;
    }
}
