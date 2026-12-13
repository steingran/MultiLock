namespace MultiLock;

/// <summary>
/// Gives distributed semaphores on keys that are known only at run time, for example a lock on <c>order:123</c>.
/// </summary>
/// <remarks>
/// <para>
/// Each key has its own semaphore with <see cref="MaxCount"/> slots (default 1: a distributed lock). Each
/// successful acquisition returns its own <see cref="SemaphoreLease"/>: the caller owns the slot until it
/// disposes the lease. Leases are independent, also for callers in the same process, and a lease is not
/// re-entrant: a caller that holds the lease of a key and asks for the same key again waits like any other
/// caller.
/// </para>
/// <para>
/// The factory keeps no state for a key that has no lease. Register the factory once, as a singleton, and
/// inject it where it is needed. It is safe to use from many threads at the same time.
/// </para>
/// </remarks>
public interface ISemaphoreFactory
{
    /// <summary>
    /// Gets the name of the factory: the namespace of its keys in the store.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Gets the maximum number of concurrent holders of the semaphore of each key.
    /// </summary>
    int MaxCount { get; }

    /// <summary>
    /// Returns the semaphore name that the store uses for a key. Use it to find the key in the store, for
    /// example in logs, in a table or in Redis.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <returns>The semaphore name of the key.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="key"/> is null, empty or whitespace.</exception>
    string GetSemaphoreName(string key);

    /// <summary>
    /// Makes one attempt to acquire a slot of the semaphore of a key.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A lease if the caller got a slot; <see langword="null"/> if all slots of the key are held.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="key"/> is null, empty or whitespace.</exception>
    /// <remarks>
    /// The call throws the exception of the provider when the store cannot be reached after
    /// <see cref="SemaphoreFactoryOptions.MaxRetryAttempts"/> retries.
    /// </remarks>
    Task<SemaphoreLease?> TryAcquireAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Waits for a slot of the semaphore of a key, at most for <paramref name="timeout"/>.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <param name="timeout">
    /// The maximum time to wait. <see cref="TimeSpan.Zero"/> makes one attempt, and
    /// <see cref="Timeout.InfiniteTimeSpan"/> waits until a slot is acquired or the call is cancelled.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A lease if the caller got a slot; <see langword="null"/> if the timeout expired.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="key"/> is null, empty or whitespace.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="timeout"/> is negative and not <see cref="Timeout.InfiniteTimeSpan"/>.
    /// </exception>
    /// <remarks>
    /// While another process holds the key, the call tries again every
    /// <see cref="SemaphoreFactoryOptions.AcquisitionInterval"/>. The call throws the exception of the provider
    /// when the store cannot be reached after <see cref="SemaphoreFactoryOptions.MaxRetryAttempts"/> retries,
    /// so a <see langword="null"/> result always means that the key was busy.
    /// </remarks>
    Task<SemaphoreLease?> TryAcquireAsync(string key, TimeSpan timeout, CancellationToken cancellationToken = default);

    /// <summary>
    /// Waits until a slot of the semaphore of a key is acquired or the call is cancelled.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The lease.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="key"/> is null, empty or whitespace.</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled.</exception>
    Task<SemaphoreLease> AcquireAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets information about the current holders of the semaphore of a key.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>Information about the semaphore of the key.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="key"/> is null, empty or whitespace.</exception>
    Task<SemaphoreInfo> GetSemaphoreInfoAsync(string key, CancellationToken cancellationToken = default);
}
