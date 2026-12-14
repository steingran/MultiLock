using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiLock.Exceptions;
using StackExchange.Redis;

namespace MultiLock.Redis;

/// <summary>
/// Redis implementation of the leader election provider.
/// Stores the leader in one key with an expiry, and changes it only in Lua scripts, so that each
/// operation is atomic.
/// </summary>
public sealed class RedisLeaderElectionProvider : ILeaderElectionProvider, IAsyncDisposable
{
    private readonly RedisLeaderElectionOptions options;
    private readonly ILogger<RedisLeaderElectionProvider> logger;
    private readonly TimeProvider timeProvider;
    private readonly RedisConnection connection;
    private volatile bool isDisposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="RedisLeaderElectionProvider"/> class.
    /// </summary>
    /// <param name="options">The Redis options.</param>
    /// <param name="logger">The logger.</param>
    /// <remarks>The provider uses the system clock (<see cref="TimeProvider.System"/>).</remarks>
    public RedisLeaderElectionProvider(
        IOptions<RedisLeaderElectionOptions> options,
        ILogger<RedisLeaderElectionProvider> logger)
        : this(options, logger, TimeProvider.System)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="RedisLeaderElectionProvider"/> class that uses the given clock.
    /// </summary>
    /// <param name="options">The provider options.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="timeProvider">
    /// The clock for lease timestamps and expiry. Give the service the same clock, so that the service and the
    /// provider agree on when a lease expires. The dependency injection methods do this.
    /// </param>
    [ActivatorUtilitiesConstructor]
    public RedisLeaderElectionProvider(
        IOptions<RedisLeaderElectionOptions> options,
        ILogger<RedisLeaderElectionProvider> logger,
        TimeProvider timeProvider)
    {
        this.options = options.Value;
        this.logger = logger;
        this.timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

        this.options.Validate();

        connection = new RedisConnection(
            this.options.ConnectionString,
            ex => this.logger.LogWarning(ex, "Error closing the Redis connection"));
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
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            IDatabase database = await GetDatabaseAsync();
            string key = GetLeaderKey(electionGroup);
            DateTimeOffset now = timeProvider.GetUtcNow();

            var leaderData = new LeaderData
            {
                LeaderId = participantId,
                LeadershipAcquiredAt = now,
                LastHeartbeat = now,
                Metadata = new Dictionary<string, string>(metadata)
            };

            string json = JsonSerializer.Serialize(leaderData);
            long leaseMs = (long)options.LeaseDuration.TotalMilliseconds;

            // Atomically acquire the key, or renew it when the caller already leads:
            // - When the key does not exist, set it with an expiry of LeaseDuration (as SET NX did) and return 1.
            // - When the key holds the caller's participant ID, replace the value (new LeadershipAcquiredAt,
            //   LastHeartbeat and metadata), reset the expiry and return 2.
            // - Otherwise return 0 and change nothing, as SET NX did. This includes a key of another Redis type
            //   and a string that is not a JSON object with the caller's LeaderId (for example a value that
            //   another program wrote).
            const string script = @"
                local kind = redis.call('TYPE', KEYS[1]).ok
                if kind == 'none' then
                    redis.call('SET', KEYS[1], ARGV[2], 'PX', ARGV[3])
                    return 1
                end
                if kind ~= 'string' then
                    return 0
                end
                local current = redis.call('GET', KEYS[1])
                local ok, data = pcall(cjson.decode, current)
                if ok and type(data) == 'table' and data.LeaderId == ARGV[1] then
                    redis.call('SET', KEYS[1], ARGV[2], 'PX', ARGV[3])
                    return 2
                end
                return 0";

            RedisResult result = await database.ScriptEvaluateAsync(script,
                [key],
                [participantId, json, leaseMs]);

            int outcome = (int)result;
            bool acquired = outcome != 0;

            if (outcome == 1)
            {
                logger.LogInformation("Successfully acquired leadership for participant {ParticipantId} in group {ElectionGroup}",
                    participantId, electionGroup);
            }
            else if (outcome == 2)
            {
                logger.LogDebug("Renewed leadership for participant {ParticipantId} in group {ElectionGroup}",
                    participantId, electionGroup);
            }
            else
            {
                logger.LogDebug("Failed to acquire leadership for participant {ParticipantId} in group {ElectionGroup}",
                    participantId, electionGroup);
            }

            return acquired;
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
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            IDatabase database = await GetDatabaseAsync();
            string key = GetLeaderKey(electionGroup);

            // Use Lua script to atomically check and delete only if we are the current leader
            const string script = @"
                local current = redis.call('GET', KEYS[1])
                if current then
                    local data = cjson.decode(current)
                    if data.LeaderId == ARGV[1] then
                        return redis.call('DEL', KEYS[1])
                    end
                end
                return 0";

            RedisResult result = await database.ScriptEvaluateAsync(script, [key], [participantId]);

            if ((int)result == 1)
            {
                logger.LogInformation("Released leadership for participant {ParticipantId} in group {ElectionGroup}",
                    participantId, electionGroup);
            }
            else
            {
                logger.LogWarning("Cannot release leadership for participant {ParticipantId} in group {ElectionGroup} - not the current leader",
                    participantId, electionGroup);
            }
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
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            IDatabase database = await GetDatabaseAsync();
            string key = GetLeaderKey(electionGroup);

            // Use Lua script to atomically check, update, and extend TTL only if we are the current leader
            const string script = @"
                local current = redis.call('GET', KEYS[1])
                if current then
                    local data = cjson.decode(current)
                    if data.LeaderId == ARGV[1] then
                        data.LastHeartbeat = ARGV[2]
                        data.Metadata = cjson.decode(ARGV[3])
                        local updated = cjson.encode(data)
                        redis.call('SET', KEYS[1], updated, 'PX', ARGV[4])
                        return 1
                    end
                end
                return 0";

            string now = timeProvider.GetUtcNow().ToString("O");
            string metadataJson = JsonSerializer.Serialize(metadata);
            long leaseMs = (long)options.LeaseDuration.TotalMilliseconds;

            RedisResult result = await database.ScriptEvaluateAsync(script,
                [key],
                [participantId, now, metadataJson, leaseMs]);

            bool success = (int)result == 1;

            if (success)
            {
                logger.LogDebug("Updated heartbeat for leader {ParticipantId} in group {ElectionGroup}",
                    participantId, electionGroup);
            }
            else
            {
                logger.LogWarning("Heartbeat update failed for participant {ParticipantId} in group {ElectionGroup} - not the current leader",
                    participantId, electionGroup);
            }

            return success;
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
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            IDatabase database = await GetDatabaseAsync();
            string key = GetLeaderKey(electionGroup);

            RedisValue value = await database.StringGetAsync(key);

            if (!value.HasValue)
            {
                return null;
            }

            LeaderData? leaderData = JsonSerializer.Deserialize<LeaderData>((string)value!);

            if (leaderData == null)
            {
                return null;
            }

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
            IDatabase database = await GetDatabaseAsync();
            await database.PingAsync();
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Health check failed for Redis provider");
            return false;
        }
    }

    /// <summary>
    /// Starts the close of the Redis connection and returns without waiting for it, so that the
    /// calling thread is not held. Use <see cref="DisposeAsync"/> to wait until the connection is closed.
    /// </summary>
    public void Dispose()
    {
        if (isDisposed) return;
        isDisposed = true;

        connection.Dispose();
    }

    /// <summary>
    /// Closes the Redis connection and waits until it is closed.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        isDisposed = true;

        await connection.DisposeAsync().ConfigureAwait(false);
    }

    private void ThrowIfDisposed()
    {
        if (isDisposed)
        {
            throw new ObjectDisposedException(nameof(RedisLeaderElectionProvider));
        }
    }

    private ValueTask<IDatabase> GetDatabaseAsync()
    {
        return connection.GetDatabaseAsync(options.Database);
    }

    private string GetLeaderKey(string electionGroup)
    {
        return $"{options.KeyPrefix}:{electionGroup}";
    }

    /// <summary>
    /// Internal class to represent leader data stored in Redis.
    /// </summary>
    private sealed class LeaderData
    {
        public string LeaderId { get; set; } = string.Empty;
        public DateTimeOffset LeadershipAcquiredAt { get; set; }
        public DateTimeOffset LastHeartbeat { get; set; }
        public Dictionary<string, string> Metadata { get; set; } = new();
    }
}
