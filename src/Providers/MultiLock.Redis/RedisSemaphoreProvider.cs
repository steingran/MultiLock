using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiLock.Exceptions;
using StackExchange.Redis;

namespace MultiLock.Redis;

/// <summary>
/// Redis implementation of the semaphore provider.
/// Uses Redis sorted sets (ZSET) for semaphore implementation with Lua scripts for atomic operations.
/// </summary>
/// <remarks>
/// <para>
/// The acquire script increments one persistent counter per key prefix and Redis Cluster slot.
/// The first new acquisition for a name migrates its old counter. Stop all old writers before
/// upgrading because they cannot read the shared counter.
/// </para>
/// <para>
/// The counter is only as durable as the Redis deployment. If Redis loses the key (no persistence,
/// a restore of an old snapshot, a failover to a replica that did not receive the last
/// increment, or a <c>FLUSHDB</c>), tokens start again from a smaller value. Do not delete the key.
/// </para>
/// </remarks>
public sealed class RedisSemaphoreProvider : IFencingTokenSemaphoreProvider, IAsyncDisposable
{
    private readonly RedisSemaphoreOptions options;
    private readonly ILogger<RedisSemaphoreProvider> logger;
    private readonly TimeProvider timeProvider;
    private readonly RedisConnection connection;
    private volatile bool isDisposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="RedisSemaphoreProvider"/> class.
    /// </summary>
    /// <param name="options">The Redis options.</param>
    /// <param name="logger">The logger.</param>
    /// <remarks>The provider uses the system clock (<see cref="TimeProvider.System"/>).</remarks>
    public RedisSemaphoreProvider(
        IOptions<RedisSemaphoreOptions> options,
        ILogger<RedisSemaphoreProvider> logger)
        : this(options, logger, TimeProvider.System)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="RedisSemaphoreProvider"/> class that uses the given clock.
    /// </summary>
    /// <param name="options">The provider options.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="timeProvider">
    /// The clock for lease timestamps and expiry. Give the service the same clock, so that the service and the
    /// provider agree on when a lease expires. The dependency injection methods do this.
    /// </param>
    [ActivatorUtilitiesConstructor]
    public RedisSemaphoreProvider(
        IOptions<RedisSemaphoreOptions> options,
        ILogger<RedisSemaphoreProvider> logger,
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
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            IDatabase database = await GetDatabaseAsync();
            string holdersKey = GetHoldersKey(semaphoreName);
            string dataKey = GetDataKey(semaphoreName);
            string fencingKey = RedisFencingKeys.Counter(options.KeyPrefix, semaphoreName);
            string legacyKey = $"{{{options.KeyPrefix}:{semaphoreName}}}:fencing";
            double now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
            double expiryTime = now - slotTimeout.TotalMilliseconds;

            // Lua script for atomic acquire operation:
            // 1. Remove expired holders
            // 2. Check if holder already exists (renew)
            // 3. Check if there's room for new holder
            // 4. Add holder if room available, with the next fencing token
            //
            // The script returns {0} when the semaphore is full, and {1, token} when the holder
            // holds a slot. The token is a decimal string, or an empty string when the slot has no
            // token (an earlier version of this library acquired it). The token is stored and
            // returned as a string, because cjson writes large numbers in exponent notation.
            const string script = @"
                -- Collect and remove expired holders, then also purge their hash data
                local expired = redis.call('ZRANGEBYSCORE', KEYS[1], '-inf', ARGV[1])
                redis.call('ZREMRANGEBYSCORE', KEYS[1], '-inf', ARGV[1])
                -- Bound the number of arguments to unpack for large semaphores.
                for i = 1, #expired, 1000 do
                    redis.call('HDEL', KEYS[2], unpack(expired, i, math.min(i + 999, #expired)))
                end

                -- Check if holder already exists
                local existingScore = redis.call('ZSCORE', KEYS[1], ARGV[2])
                if existingScore then
                    -- Renew heartbeat score; preserve original AcquiredAt from stored data
                    redis.call('ZADD', KEYS[1], ARGV[3], ARGV[2])
                    local existingToken = ''
                    local existingJson = redis.call('HGET', KEYS[2], ARGV[2])
                    if existingJson then
                        local existing = cjson.decode(existingJson)
                        local newData  = cjson.decode(ARGV[4])
                        newData['AcquiredAt'] = existing['AcquiredAt']
                        -- A renewal keeps the fencing token of the slot
                        if type(existing['FencingToken']) == 'string' then
                            existingToken = existing['FencingToken']
                            newData['FencingToken'] = existingToken
                        end
                        redis.call('HSET', KEYS[2], ARGV[2], cjson.encode(newData))
                    else
                        redis.call('HSET', KEYS[2], ARGV[2], ARGV[4])
                    end
                    return {1, existingToken}
                end

                -- Check current count
                local currentCount = redis.call('ZCARD', KEYS[1])
                if currentCount >= tonumber(ARGV[5]) then
                    return {0}
                end

                -- Compare non-negative decimal strings exactly, even above 2^53.
                local function greater(a, b)
                    return #a > #b or (#a == #b and a > b)
                end
                local legacy = redis.call('GET', KEYS[4])
                if legacy then
                    -- The old script could round the returned token up to a Lua double.
                    local issued = string.format('%.0f', tonumber(legacy))
                    if greater(issued, legacy) then legacy = issued end
                    local current = redis.call('GET', KEYS[3])
                    if not current or greater(legacy, current) then
                        redis.call('SET', KEYS[3], legacy)
                    end
                end

                -- GET returns the exact decimal string. INCR returns a Lua number.
                redis.call('INCR', KEYS[3])
                local token = redis.call('GET', KEYS[3])
                if legacy then redis.call('DEL', KEYS[4]) end
                local holderData = cjson.decode(ARGV[4])
                holderData['FencingToken'] = token
                redis.call('ZADD', KEYS[1], ARGV[3], ARGV[2])
                redis.call('HSET', KEYS[2], ARGV[2], cjson.encode(holderData))
                return {1, token}";

            var holderData = new HolderData
            {
                HolderId = holderId,
                AcquiredAt = timeProvider.GetUtcNow(),
                Metadata = new Dictionary<string, string>(metadata)
            };
            string holderDataJson = JsonSerializer.Serialize(holderData);

            RedisResult result = await database.ScriptEvaluateAsync(script,
                [holdersKey, dataKey, fencingKey, legacyKey],
                [expiryTime, holderId, now, holderDataJson, maxCount]);

            var parts = (RedisResult[])result!;
            bool acquired = (int)parts[0] == 1;

            if (!acquired)
            {
                logger.LogDebug("Failed to acquire slot for holder {HolderId} in semaphore {SemaphoreName} - full",
                    holderId, semaphoreName);
                return SemaphoreAcquireResult.NotAcquired;
            }

            logger.LogInformation("Acquired slot for holder {HolderId} in semaphore {SemaphoreName}",
                holderId, semaphoreName);

            return SemaphoreAcquireResult.Success(parts.Length > 1 ? ParseFencingToken((string?)parts[1]) : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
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
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            IDatabase database = await GetDatabaseAsync();
            string holdersKey = GetHoldersKey(semaphoreName);
            string dataKey = GetDataKey(semaphoreName);

            // Lua script to atomically remove holder from both keys
            const string script = @"
                redis.call('ZREM', KEYS[1], ARGV[1])
                redis.call('HDEL', KEYS[2], ARGV[1])
                return 1";

            await database.ScriptEvaluateAsync(script, [holdersKey, dataKey], [holderId]);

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
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            IDatabase database = await GetDatabaseAsync();
            string holdersKey = GetHoldersKey(semaphoreName);
            string dataKey = GetDataKey(semaphoreName);
            double now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();

            // Lua script to update heartbeat only if holder exists
            const string script = @"
                local existingScore = redis.call('ZSCORE', KEYS[1], ARGV[1])
                if existingScore then
                    redis.call('ZADD', KEYS[1], ARGV[2], ARGV[1])
                    local existingData = redis.call('HGET', KEYS[2], ARGV[1])
                    if existingData then
                        local data = cjson.decode(existingData)
                        data.Metadata = cjson.decode(ARGV[3])
                        redis.call('HSET', KEYS[2], ARGV[1], cjson.encode(data))
                    end
                    return 1
                end
                return 0";

            string metadataJson = JsonSerializer.Serialize(metadata);

            RedisResult result = await database.ScriptEvaluateAsync(script,
                [holdersKey, dataKey],
                [holderId, now, metadataJson]);

            bool success = (int)result == 1;

            if (success)
                logger.LogDebug("Updated heartbeat for holder {HolderId} in semaphore {SemaphoreName}",
                    holderId, semaphoreName);
            else
                logger.LogWarning("Heartbeat update failed for holder {HolderId} in semaphore {SemaphoreName} - not a holder",
                    holderId, semaphoreName);

            return success;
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
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            IDatabase database = await GetDatabaseAsync();
            string holdersKey = GetHoldersKey(semaphoreName);

            // Only count members whose score (last heartbeat as Unix milliseconds) is within the slot timeout.
            double minScore = timeProvider.GetUtcNow().Subtract(slotTimeout).ToUnixTimeMilliseconds();
            long count = await database.SortedSetLengthAsync(holdersKey, minScore, double.PositiveInfinity);
            return (int)count;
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
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            IDatabase database = await GetDatabaseAsync();
            string holdersKey = GetHoldersKey(semaphoreName);
            string dataKey = GetDataKey(semaphoreName);

            // Get all holders with their scores (heartbeat timestamps)
            SortedSetEntry[] entries = await database.SortedSetRangeByRankWithScoresAsync(holdersKey);

            if (entries.Length == 0)
                return [];

            // Batch-fetch all holder data in a single round trip instead of N individual calls.
            RedisValue[] holderIds = Array.ConvertAll(entries, e => e.Element);
            RedisValue[] dataValues = await database.HashGetAsync(dataKey, holderIds);

            var holders = new List<SemaphoreHolder>(entries.Length);
            for (int i = 0; i < entries.Length; i++)
            {
                string holderId = entries[i].Element!;
                DateTimeOffset lastHeartbeat = DateTimeOffset.FromUnixTimeMilliseconds((long)entries[i].Score);
                DateTimeOffset acquiredAt = lastHeartbeat;
                IReadOnlyDictionary<string, string> metadata = new Dictionary<string, string>();
                long? fencingToken = null;

                if (dataValues[i].HasValue)
                {
                    HolderData? holderData = JsonSerializer.Deserialize<HolderData>((string)dataValues[i]!);
                    if (holderData != null)
                    {
                        acquiredAt = holderData.AcquiredAt;
                        metadata = holderData.Metadata;
                        fencingToken = ParseFencingToken(holderData.FencingToken);
                    }
                    else
                    {
                        logger.LogWarning("Holder data for {HolderId} in semaphore {SemaphoreName} could not be deserialized; falling back to heartbeat timestamp",
                            holderId, semaphoreName);
                    }
                }

                holders.Add(new SemaphoreHolder(holderId, acquiredAt, lastHeartbeat, metadata) { FencingToken = fencingToken });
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
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            IDatabase database = await GetDatabaseAsync();
            string holdersKey = GetHoldersKey(semaphoreName);

            double? score = await database.SortedSetScoreAsync(holdersKey, holderId);
            return score.HasValue;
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
            IDatabase database = await GetDatabaseAsync();
            await database.PingAsync();
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Health check failed for Redis semaphore provider");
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
        if (!isDisposed) return;
        throw new ObjectDisposedException(nameof(RedisSemaphoreProvider));
    }

    private ValueTask<IDatabase> GetDatabaseAsync()
    {
        return connection.GetDatabaseAsync(options.Database);
    }

    // The "{prefix:name}" hash tag forces a semaphore's per-name keys into the same Redis Cluster
    // hash slot. Without it, the holders and data keys hash to different slots and every multi-key
    // Lua script (acquire/release/heartbeat) fails with CROSSSLOT on clustered deployments.
    // Harmless on standalone Redis, where the braces are just part of the key name.
    private string GetHoldersKey(string semaphoreName)
    {
        return $"{{{options.KeyPrefix}:{semaphoreName}}}:holders";
    }

    private string GetDataKey(string semaphoreName)
    {
        return $"{{{options.KeyPrefix}:{semaphoreName}}}:data";
    }

    private static long? ParseFencingToken(string? value)
    {
        return long.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long token)
            ? token
            : null;
    }

    /// <summary>
    /// Internal class to represent holder data stored in Redis.
    /// </summary>
    private sealed class HolderData
    {
        public string HolderId { get; set; } = string.Empty;
        public DateTimeOffset AcquiredAt { get; set; }
        public Dictionary<string, string> Metadata { get; set; } = new();

        // Set by the acquire script, as a decimal string. Not written by this process.
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? FencingToken { get; set; }
    }
}
