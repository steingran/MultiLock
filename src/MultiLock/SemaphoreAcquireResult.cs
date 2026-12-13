namespace MultiLock;

/// <summary>
/// The result of an attempt to acquire a semaphore slot through
/// <see cref="IFencingTokenSemaphoreProvider"/>.
/// </summary>
/// <param name="Acquired">Whether the holder holds a slot after the call.</param>
/// <param name="FencingToken">
/// The fencing token of the slot, or <see langword="null"/> if the slot was not acquired or the
/// provider cannot supply a token for it.
/// </param>
public readonly record struct SemaphoreAcquireResult(bool Acquired, long? FencingToken)
{
    /// <summary>
    /// Gets the result for an attempt that did not acquire a slot.
    /// </summary>
    public static SemaphoreAcquireResult NotAcquired => new(false, null);

    /// <summary>
    /// Creates the result for an acquired slot.
    /// </summary>
    /// <param name="fencingToken">
    /// The fencing token of the slot, or <see langword="null"/> if no token is available.
    /// </param>
    /// <returns>A result with <see cref="Acquired"/> set to <see langword="true"/>.</returns>
    public static SemaphoreAcquireResult Success(long? fencingToken) => new(true, fencingToken);
}
