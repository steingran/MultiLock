using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Consul;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiLock.Exceptions;

namespace MultiLock.Consul;

/// <summary>
/// Consul implementation of the leader election provider.
/// Uses Consul sessions and key-value store for distributed coordination.
/// </summary>
public sealed class ConsulLeaderElectionProvider : ILeaderElectionProvider, IAsyncDisposable
{
    private readonly ConsulLeaderElectionOptions options;
    private readonly ILogger<ConsulLeaderElectionProvider> logger;
    private readonly TimeProvider timeProvider;
    private readonly ConsulClient consulClient;
    private readonly Dictionary<string, ActiveSession> activeSessions = new();
    private readonly object sessionLock = new();

    // One gate per election group. It serializes acquire, heartbeat and release of a group within this
    // provider, so that concurrent calls do not create two sessions for the group, and a release cannot
    // destroy the session while an acquire renews it.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> groupGates = new();
    private volatile bool isDisposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="ConsulLeaderElectionProvider"/> class.
    /// </summary>
    /// <param name="options">The Consul options.</param>
    /// <param name="logger">The logger.</param>
    /// <remarks>The provider uses the system clock (<see cref="TimeProvider.System"/>).</remarks>
    public ConsulLeaderElectionProvider(
        IOptions<ConsulLeaderElectionOptions> options,
        ILogger<ConsulLeaderElectionProvider> logger)
        : this(options, logger, TimeProvider.System)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ConsulLeaderElectionProvider"/> class that uses the given clock.
    /// </summary>
    /// <param name="options">The provider options.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="timeProvider">
    /// The clock for lease timestamps and expiry. Give the service the same clock, so that the service and the
    /// provider agree on when a lease expires. The dependency injection methods do this.
    /// </param>
    [ActivatorUtilitiesConstructor]
    public ConsulLeaderElectionProvider(
        IOptions<ConsulLeaderElectionOptions> options,
        ILogger<ConsulLeaderElectionProvider> logger,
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
    public async Task<bool> TryAcquireLeadershipAsync(
        string electionGroup,
        string participantId,
        IReadOnlyDictionary<string, string> metadata,
        TimeSpan lockTimeout,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateElectionGroup(electionGroup);
        ParameterValidation.ValidateParticipantId(participantId);
        ParameterValidation.ValidateMetadata(metadata);
        ParameterValidation.ValidateLockTimeout(lockTimeout);

        SemaphoreSlim gate = await EnterGroupGateAsync(electionGroup, cancellationToken);
        try
        {
            bool? renewed = await TryRenewLeadershipAsync(electionGroup, participantId, metadata, cancellationToken);
            if (renewed.HasValue)
                return renewed.Value;

            // Create a session for this election attempt
            string sessionId = await CreateSessionAsync(participantId, cancellationToken);
            string key = GetLeaderKey(electionGroup);

            var leaderData = new LeaderData
            {
                LeaderId = participantId,
                LeadershipAcquiredAt = timeProvider.GetUtcNow(),
                LastHeartbeat = timeProvider.GetUtcNow(),
                Metadata = new Dictionary<string, string>(metadata),
                SessionId = sessionId
            };

            string json = JsonSerializer.Serialize(leaderData);
            byte[] value = Encoding.UTF8.GetBytes(json);

            // Try to acquire the lock using the session
            var kvPair = new KVPair(key)
            {
                Value = value,
                Session = sessionId
            };

            WriteResult<bool>? acquireResult = await consulClient.KV.Acquire(kvPair, cancellationToken);

            if (acquireResult.Response)
            {
                lock (sessionLock)
                {
                    activeSessions[electionGroup] = new ActiveSession(sessionId, participantId);
                }

                logger.LogInformation("Successfully acquired leadership for participant {ParticipantId} in group {ElectionGroup}",
                    participantId, electionGroup);

                return true;
            }
            else
            {
                // Failed to acquire, destroy the session
                await consulClient.Session.Destroy(sessionId, cancellationToken);

                logger.LogDebug("Failed to acquire leadership for participant {ParticipantId} in group {ElectionGroup}",
                    participantId, electionGroup);

                return false;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error acquiring leadership for participant {ParticipantId} in group {ElectionGroup}",
                participantId, electionGroup);
            throw new LeaderElectionProviderException("Failed to acquire leadership", ex);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task ReleaseLeadershipAsync(
        string electionGroup,
        string participantId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateElectionGroup(electionGroup);
        ParameterValidation.ValidateParticipantId(participantId);

        SemaphoreSlim gate = await EnterGroupGateAsync(electionGroup, cancellationToken);
        try
        {
            ActiveSession? session;
            lock (sessionLock)
            {
                // Only the participant that holds the session may release it; a release by another participant
                // of the group must not end the leadership of the current leader.
                if (!activeSessions.TryGetValue(electionGroup, out session) || session.ParticipantId != participantId)
                {
                    logger.LogWarning("No active session found for participant {ParticipantId} in group {ElectionGroup}",
                        participantId, electionGroup);
                    return;
                }

                activeSessions.Remove(electionGroup);
            }

            // Destroy the session, which will automatically release any locks
            await consulClient.Session.Destroy(session.SessionId, cancellationToken);

            logger.LogInformation("Released leadership for participant {ParticipantId} in group {ElectionGroup}",
                participantId, electionGroup);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error releasing leadership for participant {ParticipantId} in group {ElectionGroup}",
                participantId, electionGroup);
            throw new LeaderElectionProviderException("Failed to release leadership", ex);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<bool> UpdateHeartbeatAsync(
        string electionGroup,
        string participantId,
        IReadOnlyDictionary<string, string> metadata,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateElectionGroup(electionGroup);
        ParameterValidation.ValidateParticipantId(participantId);
        ParameterValidation.ValidateMetadata(metadata);

        SemaphoreSlim gate = await EnterGroupGateAsync(electionGroup, cancellationToken);
        try
        {
            string sessionId;
            lock (sessionLock)
            {
                // A session that this provider holds for another participant of the group does not make this
                // participant the leader, and must not be kept alive on its behalf.
                if (!activeSessions.TryGetValue(electionGroup, out ActiveSession? session) || session.ParticipantId != participantId)
                    return false;

                sessionId = session.SessionId;
            }

            // Renew the session. Session.Renew throws SessionExpiredException (rather than returning a null
            // response) when the session no longer exists, for example after its TTL expired. Either way the
            // session no longer locks the key, so this participant is no longer the leader.
            WriteResult<SessionEntry>? renewResult;
            try
            {
                renewResult = await consulClient.Session.Renew(sessionId, cancellationToken);
            }
            catch (SessionExpiredException ex)
            {
                logger.LogWarning(ex, "Consul session {SessionId} for participant {ParticipantId} in group {ElectionGroup} has expired",
                    sessionId, participantId, electionGroup);
                renewResult = null;
            }

            if (renewResult?.Response == null)
            {
                // Session expired or doesn't exist
                RemoveSessionIfCurrent(electionGroup, sessionId);
                return false;
            }

            // Update the key value with new heartbeat
            string key = GetLeaderKey(electionGroup);
            QueryResult<KVPair>? getResult = await consulClient.KV.Get(key, cancellationToken);

            if (getResult.Response?.Session != sessionId)
            {
                // We no longer hold the lock
                RemoveSessionIfCurrent(electionGroup, sessionId);
                return false;
            }

            LeaderData? existingData = JsonSerializer.Deserialize<LeaderData>(Encoding.UTF8.GetString(getResult.Response.Value));
            if (existingData?.LeaderId != participantId)
                return false;

            existingData.LastHeartbeat = timeProvider.GetUtcNow();
            existingData.Metadata = new Dictionary<string, string>(metadata);

            string json = JsonSerializer.Serialize(existingData);
            byte[] value = Encoding.UTF8.GetBytes(json);

            var kvPair = new KVPair(key)
            {
                Value = value,
                Session = sessionId,
                ModifyIndex = getResult.Response.ModifyIndex
            };

            WriteResult<bool>? putResult = await consulClient.KV.CAS(kvPair, cancellationToken);

            logger.LogDebug("Updated heartbeat for leader {ParticipantId} in group {ElectionGroup}",
                participantId, electionGroup);

            return putResult.Response;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error updating heartbeat for participant {ParticipantId} in group {ElectionGroup}",
                participantId, electionGroup);
            throw new LeaderElectionProviderException("Failed to update heartbeat", ex);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<LeaderInfo?> GetCurrentLeaderAsync(
        string electionGroup,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateElectionGroup(electionGroup);

        try
        {
            string key = GetLeaderKey(electionGroup);
            QueryResult<KVPair>? getResult = await consulClient.KV.Get(key, cancellationToken);

            if (getResult.Response?.Value == null)
                return null;

            // Only a key that a session locks names a leader. Destroying the session (on release) or the
            // session expiring unlocks the key but keeps its value, so an unlocked key means that there is no leader.
            if (string.IsNullOrEmpty(getResult.Response.Session))
                return null;

            LeaderData? leaderData = JsonSerializer.Deserialize<LeaderData>(Encoding.UTF8.GetString(getResult.Response.Value));

            if (leaderData == null)
                return null;

            return new LeaderInfo(
                leaderData.LeaderId,
                leaderData.LeadershipAcquiredAt,
                leaderData.LastHeartbeat,
                leaderData.Metadata);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error getting current leader for group {ElectionGroup}", electionGroup);
            throw new LeaderElectionProviderException("Failed to get current leader", ex);
        }
    }

    /// <inheritdoc />
    public async Task<bool> IsLeaderAsync(
        string electionGroup,
        string participantId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateElectionGroup(electionGroup);
        ParameterValidation.ValidateParticipantId(participantId);
        LeaderInfo? leader = await GetCurrentLeaderAsync(electionGroup, cancellationToken);
        return leader?.LeaderId == participantId;
    }

    /// <inheritdoc />
    public async Task<bool> HealthCheckAsync(CancellationToken cancellationToken = default)
    {
        if (isDisposed)
        {
            return false;
        }

        try
        {
            QueryResult<Dictionary<string, Dictionary<string, dynamic>>>? result = await consulClient.Agent.Self(cancellationToken);
            return result.StatusCode == System.Net.HttpStatusCode.OK;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Health check failed for Consul provider");
            return false;
        }
    }

    /// <summary>
    /// Asynchronously disposes the Consul leader election provider and releases all resources.
    /// </summary>
    /// <remarks>
    /// This method performs the following cleanup operations:
    /// <list type="bullet">
    /// <item><description>Destroys all active Consul sessions asynchronously</description></item>
    /// <item><description>Disposes the Consul client</description></item>
    /// </list>
    /// This method is idempotent and can be called multiple times safely.
    /// After disposal, all provider methods will throw <see cref="ObjectDisposedException"/>.
    /// </remarks>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous disposal operation.</returns>
    public async ValueTask DisposeAsync()
    {
        if (isDisposed) return;
        isDisposed = true;

        // Clean up active sessions
        var sessionsToDestroy = new List<string>();
        lock (sessionLock)
        {
            sessionsToDestroy.AddRange(activeSessions.Values.Select(session => session.SessionId));
            activeSessions.Clear();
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

    /// <summary>
    /// Synchronously disposes the Consul leader election provider and releases all resources.
    /// </summary>
    /// <remarks>
    /// This method calls <see cref="DisposeAsync"/> and blocks until completion.
    /// Prefer using <see cref="DisposeAsync"/> when possible to avoid blocking.
    /// This method is idempotent and can be called multiple times safely.
    /// After disposal, all provider methods will throw <see cref="ObjectDisposedException"/>.
    /// The disposal is executed on a thread pool thread to avoid potential deadlocks in synchronization contexts.
    /// </remarks>
    public void Dispose()
    {
        Task.Run(() => DisposeAsync().AsTask()).GetAwaiter().GetResult();
    }

    private void ThrowIfDisposed()
    {
        if (!isDisposed) return;
        throw new ObjectDisposedException(nameof(ConsulLeaderElectionProvider));
    }

    private async Task<string> CreateSessionAsync(string participantId, CancellationToken cancellationToken)
    {
        var sessionEntry = new SessionEntry
        {
            Name = $"leader-election-{participantId}",
            TTL = options.SessionTtl,
            LockDelay = options.SessionLockDelay,
            Behavior = SessionBehavior.Release
        };

        WriteResult<string>? createResult = await consulClient.Session.Create(sessionEntry, cancellationToken);
        return createResult.Response;
    }

    /// <summary>
    /// Renews leadership when this provider already holds a session for the election group and that session
    /// still locks the key on behalf of the participant. Must be called while holding the group's gate.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the leadership was renewed; <see langword="false"/> when this provider's
    /// session locks the key for another participant; <see langword="null"/> when this provider holds no usable
    /// session for the group, so the caller must try to acquire the key with a new session.
    /// </returns>
    private async Task<bool?> TryRenewLeadershipAsync(
        string electionGroup,
        string participantId,
        IReadOnlyDictionary<string, string> metadata,
        CancellationToken cancellationToken)
    {
        ActiveSession? session;
        lock (sessionLock)
        {
            if (!activeSessions.TryGetValue(electionGroup, out session))
                return null;
        }

        string sessionId = session.SessionId;
        string key = GetLeaderKey(electionGroup);

        if (session.ParticipantId != participantId)
        {
            // This provider holds the group's session for another participant. Do not renew that session: a
            // participant that keeps trying to acquire must not keep a leader that stopped heartbeating alive.
            QueryResult<KVPair>? current = await consulClient.KV.Get(key, cancellationToken);
            if (current.Response?.Session == sessionId)
            {
                logger.LogDebug("Failed to acquire leadership for participant {ParticipantId} in group {ElectionGroup}: the group is led by {LeaderId}",
                    participantId, electionGroup, session.ParticipantId);
                return false;
            }

            await ForgetLostSessionAsync(electionGroup, sessionId, cancellationToken);
            return null;
        }

        // Session.Renew throws SessionExpiredException when the session no longer exists.
        WriteResult<SessionEntry>? renewResult;
        try
        {
            renewResult = await consulClient.Session.Renew(sessionId, cancellationToken);
        }
        catch (SessionExpiredException ex)
        {
            logger.LogDebug(ex, "Consul session {SessionId} for group {ElectionGroup} has expired; acquiring with a new session",
                sessionId, electionGroup);
            renewResult = null;
        }

        if (renewResult?.Response == null)
        {
            RemoveSessionIfCurrent(electionGroup, sessionId);
            return null;
        }

        // Only the key's lock proves leadership: the value alone stays after the lock is gone.
        QueryResult<KVPair>? getResult = await consulClient.KV.Get(key, cancellationToken);

        if (getResult.Response?.Session == sessionId)
        {
            DateTimeOffset now = timeProvider.GetUtcNow();
            var leaderData = new LeaderData
            {
                LeaderId = participantId,
                LeadershipAcquiredAt = now,
                LastHeartbeat = now,
                Metadata = new Dictionary<string, string>(metadata),
                SessionId = sessionId
            };

            // Acquiring with the session that already holds the lock updates the value and keeps the lock.
            // Consul refuses it if another session took the key in the meantime.
            var kvPair = new KVPair(key)
            {
                Value = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(leaderData)),
                Session = sessionId
            };

            WriteResult<bool>? acquireResult;
            try
            {
                acquireResult = await consulClient.KV.Acquire(kvPair, cancellationToken);
            }
            catch (ConsulRequestException ex) when (IsInvalidSessionError(ex))
            {
                // The session was invalidated after it was renewed, for example because it expired or was
                // destroyed. It no longer locks the key, so acquire with a new session.
                logger.LogDebug(ex, "Consul session {SessionId} for group {ElectionGroup} became invalid during renewal; acquiring with a new session",
                    sessionId, electionGroup);
                RemoveSessionIfCurrent(electionGroup, sessionId);
                return null;
            }

            if (acquireResult.Response)
            {
                logger.LogInformation("Renewed leadership for participant {ParticipantId} in group {ElectionGroup}",
                    participantId, electionGroup);
                return true;
            }
        }

        await ForgetLostSessionAsync(electionGroup, sessionId, cancellationToken);
        return null;
    }

    /// <summary>
    /// Tells whether Consul refused a KV acquire because the session does not exist (any more). Consul answers
    /// such a request with HTTP 500 and the message <c>invalid session "&lt;id&gt;"</c>; other errors are not
    /// session errors and must not be hidden.
    /// </summary>
    private static bool IsInvalidSessionError(ConsulRequestException ex) =>
        ex.StatusCode == System.Net.HttpStatusCode.InternalServerError &&
        ex.Message.Contains("invalid session", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Forgets a session that is alive but no longer locks the key of the election group, and destroys it, so
    /// that it does not linger until its TTL runs out. Failing to destroy it is logged but not an error.
    /// </summary>
    private async Task ForgetLostSessionAsync(string electionGroup, string sessionId, CancellationToken cancellationToken)
    {
        RemoveSessionIfCurrent(electionGroup, sessionId);
        try
        {
            await consulClient.Session.Destroy(sessionId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Error destroying Consul session {SessionId} that no longer locks the key of group {ElectionGroup}",
                sessionId, electionGroup);
        }
    }

    /// <summary>
    /// Waits for the gate of the election group. Checks again that the provider is not disposed once the gate
    /// is held, because disposal may have started while the caller waited.
    /// </summary>
    private async Task<SemaphoreSlim> EnterGroupGateAsync(string electionGroup, CancellationToken cancellationToken)
    {
        SemaphoreSlim gate = groupGates.GetOrAdd(electionGroup, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        if (isDisposed)
        {
            gate.Release();
            throw new ObjectDisposedException(nameof(ConsulLeaderElectionProvider));
        }

        return gate;
    }

    /// <summary>
    /// Forgets the session of an election group, but only if it is still the given session. A heartbeat that
    /// finds its session lost must not forget a newer session that an acquire registered in the meantime.
    /// </summary>
    private void RemoveSessionIfCurrent(string electionGroup, string sessionId)
    {
        lock (sessionLock)
        {
            if (activeSessions.TryGetValue(electionGroup, out ActiveSession? current) && current.SessionId == sessionId)
                activeSessions.Remove(electionGroup);
        }
    }

    /// <summary>
    /// The session that this provider holds for an election group, and the participant it holds it for.
    /// </summary>
    private sealed record ActiveSession(string SessionId, string ParticipantId);

    private string GetLeaderKey(string electionGroup)
    {
        return $"{options.KeyPrefix}/{electionGroup}";
    }

    /// <summary>
    /// Internal class to represent leader data stored in Consul.
    /// </summary>
    private sealed class LeaderData
    {
        public string LeaderId { get; init; } = string.Empty;
        public DateTimeOffset LeadershipAcquiredAt { get; init; }
        public DateTimeOffset LastHeartbeat { get; set; }
        public Dictionary<string, string> Metadata { get; set; } = new();
        public string SessionId { get; init; } = string.Empty;
    }
}
