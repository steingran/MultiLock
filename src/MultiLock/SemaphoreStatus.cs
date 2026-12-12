namespace MultiLock;

/// <summary>
/// Represents the current status of a semaphore participant.
/// </summary>
/// <param name="IsHolding">Whether this participant currently holds a slot.</param>
/// <param name="CurrentCount">The current number of holders in the semaphore.</param>
/// <param name="MaxCount">The maximum number of concurrent holders allowed.</param>
/// <param name="LastAcquisitionAttempt">The time of the last acquisition attempt.</param>
/// <param name="NextAcquisitionAttempt">The scheduled time for the next acquisition attempt, if any.</param>
public sealed record SemaphoreStatus(
    bool IsHolding,
    int CurrentCount,
    int MaxCount,
    DateTimeOffset? LastAcquisitionAttempt,
    DateTimeOffset? NextAcquisitionAttempt)
{
    /// <summary>
    /// Gets a value indicating whether this status reflects an actual observation from the provider.
    /// This is <c>false</c> only for the initial <see cref="Unknown"/> state, before the first
    /// provider read. While unknown, availability is reported conservatively as none.
    /// </summary>
    public bool HasInformation { get; init; } = true;

    /// <summary>
    /// Gets the fencing token of the slot that this participant holds, or <see langword="null"/>
    /// when the participant holds no slot or the provider cannot supply a token.
    /// </summary>
    /// <remarks>
    /// The token is strictly larger than the token of each earlier acquisition of the same
    /// semaphore, and it does not change while heartbeats renew the slot. Send it with each write
    /// to the protected resource, so that the resource can refuse a write from a holder that lost
    /// the slot. See <see cref="IFencingTokenSemaphoreProvider"/>.
    /// </remarks>
    public long? FencingToken { get; init; }

    /// <summary>
    /// Gets the number of available slots in the semaphore. Returns 0 while the status is
    /// <see cref="Unknown"/> so callers don't act on unobserved capacity.
    /// </summary>
    public int AvailableSlots => HasInformation ? Math.Max(0, MaxCount - CurrentCount) : 0;

    /// <summary>
    /// Gets a value indicating whether the semaphore has available slots.
    /// </summary>
    public bool HasAvailableSlots => AvailableSlots > 0;

    /// <summary>
    /// Creates a status indicating the participant is holding a slot.
    /// </summary>
    /// <param name="currentCount">The current number of holders.</param>
    /// <param name="maxCount">The maximum number of holders.</param>
    /// <returns>A new <see cref="SemaphoreStatus"/> instance.</returns>
    public static SemaphoreStatus Holding(int currentCount, int maxCount) =>
        Holding(currentCount, maxCount, fencingToken: null, TimeProvider.System.GetUtcNow());

    /// <summary>
    /// Creates a status indicating the participant is holding a slot that has a fencing token.
    /// </summary>
    /// <param name="currentCount">The current number of holders.</param>
    /// <param name="maxCount">The maximum number of holders.</param>
    /// <param name="fencingToken">
    /// The fencing token of the held slot, or <see langword="null"/> if no token is available.
    /// </param>
    /// <returns>A new <see cref="SemaphoreStatus"/> instance.</returns>
    public static SemaphoreStatus Holding(int currentCount, int maxCount, long? fencingToken) =>
        Holding(currentCount, maxCount, fencingToken, TimeProvider.System.GetUtcNow());

    /// <summary>
    /// Creates a status indicating the participant is holding a slot, with the time of the attempt taken
    /// from the clock of the service.
    /// </summary>
    internal static SemaphoreStatus Holding(int currentCount, int maxCount, long? fencingToken, DateTimeOffset now) =>
        new(true, currentCount, maxCount, now, null) { FencingToken = fencingToken };

    /// <summary>
    /// Creates a status indicating the participant is waiting for a slot.
    /// </summary>
    /// <param name="currentCount">The current number of holders.</param>
    /// <param name="maxCount">The maximum number of holders.</param>
    /// <param name="nextAttempt">The scheduled time for the next acquisition attempt.</param>
    /// <returns>A new <see cref="SemaphoreStatus"/> instance.</returns>
    public static SemaphoreStatus Waiting(int currentCount, int maxCount, DateTimeOffset? nextAttempt) =>
        Waiting(currentCount, maxCount, nextAttempt, TimeProvider.System.GetUtcNow());

    /// <summary>
    /// Creates a status indicating the participant is waiting for a slot, with the time of the attempt taken
    /// from the clock of the service.
    /// </summary>
    internal static SemaphoreStatus Waiting(int currentCount, int maxCount, DateTimeOffset? nextAttempt, DateTimeOffset now) =>
        new(false, currentCount, maxCount, now, nextAttempt);

    /// <summary>
    /// Creates a status indicating no semaphore information is available.
    /// </summary>
    /// <param name="maxCount">The maximum number of holders.</param>
    /// <returns>A new <see cref="SemaphoreStatus"/> instance.</returns>
    public static SemaphoreStatus Unknown(int maxCount) =>
        new(false, 0, maxCount, null, null) { HasInformation = false };
}

