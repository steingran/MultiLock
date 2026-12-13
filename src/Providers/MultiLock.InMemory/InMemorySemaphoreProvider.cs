using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MultiLock.InMemory;

/// <summary>
/// In-memory implementation of the semaphore provider.
/// This provider is intended for testing and development scenarios only.
/// It does not provide true distributed coordination across multiple processes or machines.
/// </summary>
/// <remarks>
/// <para>
/// Fencing tokens come from one counter for all semaphore names that this provider instance keeps
/// in memory. Each new acquisition of any name gets a larger token, so the tokens of each name
/// increase, but they are not consecutive. The tokens are correct for all services that share the
/// provider instance. The counter starts again when the process restarts, so do not store these
/// tokens in a durable resource.
/// </para>
/// <para>
/// A semaphore name that has no holders after a release or an expiry cleanup leaves no entry.
/// A name whose holders all expired without a release keeps its entry until a later acquisition
/// of that name removes the expired holders, or until the provider is disposed.
/// </para>
/// </remarks>
public sealed class InMemorySemaphoreProvider : IFencingTokenSemaphoreProvider
{
    private readonly ILogger<InMemorySemaphoreProvider> logger;
    private readonly TimeProvider timeProvider;
    // All access is serialized through @lock, so plain Dictionary is sufficient.
    private readonly Dictionary<string, Dictionary<string, SemaphoreSlotRecord>> semaphores = new();
    // The last fencing token of all semaphore names. One counter for all names keeps no state for a
    // name without holders, and a later acquisition of a name still gets a larger token.
    private long lastFencingToken;
    private readonly object @lock = new();
    private volatile bool isDisposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="InMemorySemaphoreProvider"/> class.
    /// </summary>
    /// <param name="logger">The logger.</param>
    /// <remarks>The provider uses the system clock (<see cref="TimeProvider.System"/>).</remarks>
    public InMemorySemaphoreProvider(ILogger<InMemorySemaphoreProvider> logger)
        : this(logger, TimeProvider.System)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="InMemorySemaphoreProvider"/> class that uses the given clock.
    /// </summary>
    /// <param name="logger">The logger.</param>
    /// <param name="timeProvider">
    /// The clock for lease timestamps and expiry. Give the service the same clock, so that the service and the
    /// provider agree on when a lease expires. The dependency injection methods do this.
    /// </param>
    [ActivatorUtilitiesConstructor]
    public InMemorySemaphoreProvider(
        ILogger<InMemorySemaphoreProvider> logger,
        TimeProvider timeProvider)
    {
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        this.timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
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
    public Task<SemaphoreAcquireResult> TryAcquireWithFencingTokenAsync(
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
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<SemaphoreAcquireResult>(cancellationToken);

        lock (@lock)
        {
            // Re-check inside the lock: a caller can pass the pre-lock ThrowIfDisposed() and then
            // block here while Dispose() runs (Dispose() takes the same lock). Without this check it
            // would proceed to repopulate state on an already-disposed provider.
            ThrowIfDisposed();

            DateTimeOffset now = timeProvider.GetUtcNow();
            DateTimeOffset expiryTime = now.Subtract(slotTimeout);

            if (!semaphores.TryGetValue(semaphoreName, out Dictionary<string, SemaphoreSlotRecord>? holders))
            {
                holders = new Dictionary<string, SemaphoreSlotRecord>();
                semaphores[semaphoreName] = holders;
            }

            // Clean up expired slots
            CleanupExpiredSlots(holders, expiryTime);

            // Check if holder already has a slot
            if (holders.TryGetValue(holderId, out SemaphoreSlotRecord? existingSlot))
            {
                // Renew the existing slot
                var renewedSlot = new SemaphoreSlotRecord(
                    holderId, existingSlot.AcquiredAt, now, new Dictionary<string, string>(metadata), existingSlot.FencingToken);
                holders[holderId] = renewedSlot;

                logger.LogDebug("Renewed existing slot for holder {HolderId} in semaphore {SemaphoreName}",
                    holderId, semaphoreName);

                // A renewal keeps the token of the slot.
                return Task.FromResult(SemaphoreAcquireResult.Success(existingSlot.FencingToken));
            }

            // Check if there's room for a new slot. A refused acquisition leaves the holders
            // dictionary with at least one holder (maxCount is at least 1), so no empty entry stays.
            if (holders.Count >= maxCount)
            {
                logger.LogDebug("Semaphore {SemaphoreName} is full ({CurrentCount}/{MaxCount}). Cannot acquire slot for holder {HolderId}",
                    semaphoreName, holders.Count, maxCount, holderId);

                return Task.FromResult(SemaphoreAcquireResult.NotAcquired);
            }

            // Acquire a new slot. Each new slot gets the next token of the provider instance.
            long fencingToken = ++lastFencingToken;

            var newSlot = new SemaphoreSlotRecord(holderId, now, now, new Dictionary<string, string>(metadata), fencingToken);
            holders[holderId] = newSlot;

            logger.LogInformation("Successfully acquired slot for holder {HolderId} in semaphore {SemaphoreName} ({CurrentCount}/{MaxCount})",
                holderId, semaphoreName, holders.Count, maxCount);

            return Task.FromResult(SemaphoreAcquireResult.Success(fencingToken));
        }
    }

    /// <inheritdoc />
    public Task ReleaseAsync(
        string semaphoreName,
        string holderId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateSemaphoreName(semaphoreName);
        ParameterValidation.ValidateHolderId(holderId);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled(cancellationToken);

        lock (@lock)
        {
            ThrowIfDisposed();

            if (!semaphores.TryGetValue(semaphoreName, out Dictionary<string, SemaphoreSlotRecord>? holders))
                return Task.CompletedTask;

            if (holders.Remove(holderId))
            {
                logger.LogInformation("Released slot for holder {HolderId} in semaphore {SemaphoreName}",
                    holderId, semaphoreName);
            }

            // A name without holders leaves no entry.
            if (holders.Count == 0)
                semaphores.Remove(semaphoreName);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<bool> UpdateHeartbeatAsync(
        string semaphoreName,
        string holderId,
        IReadOnlyDictionary<string, string> metadata,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateSemaphoreName(semaphoreName);
        ParameterValidation.ValidateHolderId(holderId);
        ParameterValidation.ValidateMetadata(metadata);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<bool>(cancellationToken);

        lock (@lock)
        {
            ThrowIfDisposed();

            if (!semaphores.TryGetValue(semaphoreName, out Dictionary<string, SemaphoreSlotRecord>? holders))
            {
                logger.LogWarning("Heartbeat update failed for holder {HolderId} in semaphore {SemaphoreName} - semaphore not found",
                    holderId, semaphoreName);
                return Task.FromResult(false);
            }

            if (!holders.TryGetValue(holderId, out SemaphoreSlotRecord? existingSlot))
            {
                logger.LogWarning("Heartbeat update failed for holder {HolderId} in semaphore {SemaphoreName} - not a current holder",
                    holderId, semaphoreName);
                return Task.FromResult(false);
            }

            var updatedSlot = new SemaphoreSlotRecord(
                holderId,
                existingSlot.AcquiredAt,
                timeProvider.GetUtcNow(),
                new Dictionary<string, string>(metadata),
                existingSlot.FencingToken);

            holders[holderId] = updatedSlot;

            logger.LogDebug("Updated heartbeat for holder {HolderId} in semaphore {SemaphoreName}",
                holderId, semaphoreName);

            return Task.FromResult(true);
        }
    }

    /// <inheritdoc />
    public Task<int> GetCurrentCountAsync(
        string semaphoreName,
        TimeSpan slotTimeout,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateSemaphoreName(semaphoreName);
        ParameterValidation.ValidateSlotTimeout(slotTimeout);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<int>(cancellationToken);

        lock (@lock)
        {
            ThrowIfDisposed();

            if (!semaphores.TryGetValue(semaphoreName, out Dictionary<string, SemaphoreSlotRecord>? holders))
                return Task.FromResult(0);

            DateTimeOffset expiryTime = timeProvider.GetUtcNow().Subtract(slotTimeout);
            int count = holders.Values.Count(slot => slot.LastHeartbeat >= expiryTime);
            return Task.FromResult(count);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<SemaphoreHolder>> GetHoldersAsync(
        string semaphoreName,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateSemaphoreName(semaphoreName);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<IReadOnlyList<SemaphoreHolder>>(cancellationToken);

        lock (@lock)
        {
            ThrowIfDisposed();

            if (!semaphores.TryGetValue(semaphoreName, out Dictionary<string, SemaphoreSlotRecord>? holders))
                return Task.FromResult<IReadOnlyList<SemaphoreHolder>>(Array.Empty<SemaphoreHolder>());

            List<SemaphoreHolder> result = holders.Values
                .Select(slot => new SemaphoreHolder(slot.HolderId, slot.AcquiredAt, slot.LastHeartbeat, slot.Metadata)
                {
                    FencingToken = slot.FencingToken
                })
                .ToList();

            return Task.FromResult<IReadOnlyList<SemaphoreHolder>>(result);
        }
    }

    /// <inheritdoc />
    public Task<bool> IsHoldingAsync(
        string semaphoreName,
        string holderId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateSemaphoreName(semaphoreName);
        ParameterValidation.ValidateHolderId(holderId);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<bool>(cancellationToken);

        lock (@lock)
        {
            ThrowIfDisposed();

            if (!semaphores.TryGetValue(semaphoreName, out Dictionary<string, SemaphoreSlotRecord>? holders))
                return Task.FromResult(false);

            return Task.FromResult(holders.ContainsKey(holderId));
        }
    }

    /// <inheritdoc />
    public Task<bool> HealthCheckAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(!isDisposed);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // Serialize with the same lock used by all read/write operations so concurrent
        // Acquire/Release/Heartbeat calls see a fully consistent disposed state.
        lock (@lock)
        {
            if (isDisposed) return;
            isDisposed = true;
            semaphores.Clear();
        }
    }

    /// <summary>
    /// Gets the number of semaphore names that have an entry. For tests only.
    /// </summary>
    internal int SemaphoreNameCount
    {
        get
        {
            lock (@lock)
                return semaphores.Count;
        }
    }

    private void ThrowIfDisposed()
    {
        if (!isDisposed) return;
        throw new ObjectDisposedException(nameof(InMemorySemaphoreProvider));
    }

    private static void CleanupExpiredSlots(Dictionary<string, SemaphoreSlotRecord> holders, DateTimeOffset expiryTime)
    {
        List<string> expiredKeys = holders
            .Where(kvp => kvp.Value.LastHeartbeat < expiryTime)
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (string key in expiredKeys)
            holders.Remove(key);
    }
}
