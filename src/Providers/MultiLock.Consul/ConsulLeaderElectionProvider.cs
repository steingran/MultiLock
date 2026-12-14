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
    private readonly Dictionary<string, string> activeSessions = new();
    private readonly object sessionLock = new();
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

        try
        {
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
                    activeSessions[electionGroup] = sessionId;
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

        try
        {
            string? sessionId;
            lock (sessionLock)
            {
                if (!activeSessions.Remove(electionGroup, out sessionId))
                {
                    logger.LogWarning("No active session found for participant {ParticipantId} in group {ElectionGroup}",
                        participantId, electionGroup);
                    return;
                }
            }

            // Destroy the session, which will automatically release any locks
            await consulClient.Session.Destroy(sessionId, cancellationToken);

            logger.LogInformation("Released leadership for participant {ParticipantId} in group {ElectionGroup}",
                participantId, electionGroup);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error releasing leadership for participant {ParticipantId} in group {ElectionGroup}",
                participantId, electionGroup);
            throw new LeaderElectionProviderException("Failed to release leadership", ex);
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

        try
        {
            string? sessionId;
            lock (sessionLock)
            {
                if (!activeSessions.TryGetValue(electionGroup, out sessionId))
                    return false;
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
            sessionsToDestroy.AddRange(activeSessions.Values);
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
    /// Forgets the session of an election group, but only if it is still the given session. A heartbeat that
    /// finds its session lost must not forget a newer session that an acquire registered in the meantime.
    /// </summary>
    private void RemoveSessionIfCurrent(string electionGroup, string sessionId)
    {
        lock (sessionLock)
        {
            if (activeSessions.TryGetValue(electionGroup, out string? current) && current == sessionId)
                activeSessions.Remove(electionGroup);
        }
    }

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
