namespace MultiLock;

/// <summary>
/// Represents information about a holder of a semaphore slot.
/// </summary>
/// <param name="HolderId">The unique identifier of the holder.</param>
/// <param name="AcquiredAt">The time when the slot was acquired.</param>
/// <param name="LastHeartbeat">The time of the last heartbeat update.</param>
/// <param name="Metadata">Optional metadata associated with the holder.</param>
public sealed record SemaphoreHolder(
    string HolderId,
    DateTimeOffset AcquiredAt,
    DateTimeOffset LastHeartbeat,
    IReadOnlyDictionary<string, string> Metadata)
{
    /// <summary>
    /// Gets the fencing token of the holder's slot, or <see langword="null"/> if the provider
    /// cannot supply a token for this slot.
    /// </summary>
    /// <remarks>
    /// The Consul provider does not report the tokens of holders, and a slot that an earlier
    /// version of this library acquired has no token.
    /// </remarks>
    public long? FencingToken { get; init; }

    /// <summary>
    /// Determines whether the holder's slot is still healthy based on the specified timeout.
    /// </summary>
    /// <param name="timeout">The timeout duration after which a slot is considered unhealthy.</param>
    /// <returns>True if the slot is healthy; otherwise, false.</returns>
    public bool IsHealthy(TimeSpan timeout) => IsHealthy(timeout, TimeProvider.System);

    /// <summary>
    /// Determines whether the holder's slot is still healthy based on the specified timeout, measured with the given clock.
    /// </summary>
    /// <param name="timeout">The timeout duration after which a slot is considered unhealthy.</param>
    /// <param name="timeProvider">The clock to compare <see cref="LastHeartbeat"/> with. Use the clock of the provider.</param>
    /// <returns>True if the slot is healthy; otherwise, false.</returns>
    public bool IsHealthy(TimeSpan timeout, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        return timeProvider.GetUtcNow() - LastHeartbeat < timeout;
    }
}

