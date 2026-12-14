namespace MultiLock;

/// <summary>
/// Defines the contract for a high-level distributed semaphore service.
/// Provides automatic heartbeat renewal, retry logic, and lifecycle management.
/// </summary>
/// <remarks>
/// <para>
/// One service instance holds at most one slot, also when <see cref="MaxCount"/> is larger than 1.
/// <see cref="MaxCount"/> limits the number of service instances that hold a slot at the same time.
/// </para>
/// <para>
/// When <see cref="SemaphoreOptions.AutoStart"/> is false, the slot belongs to one caller at a time.
/// While one caller holds the slot, <see cref="TryAcquireAsync"/> and <see cref="AcquireScopeAsync"/>
/// from other callers in the same process return <c>false</c> and <c>null</c>, and
/// <c>WaitForSlotAsync</c> waits until the slot is released. Thus the semaphore also excludes
/// concurrent callers in one process, and with <see cref="MaxCount"/> = 1 it is a distributed lock.
/// </para>
/// <para>
/// When <see cref="SemaphoreOptions.AutoStart"/> is true, the slot belongs to the service instance
/// and not to a caller. The acquire and wait methods then report whether the instance holds its
/// slot, and they do not exclude concurrent callers in the same process.
/// </para>
/// </remarks>
public interface ISemaphoreService : IAsyncDisposable
{
    /// <summary>
    /// Gets the current status of this participant in the semaphore.
    /// </summary>
    SemaphoreStatus CurrentStatus { get; }

    /// <summary>
    /// Gets a value indicating whether this participant currently holds a slot.
    /// </summary>
    /// <remarks>
    /// This is the state of the service instance. It does not tell which caller owns the slot. Use
    /// the result of <see cref="TryAcquireAsync"/>, <see cref="AcquireScopeAsync"/> or
    /// <c>WaitForSlotAsync</c> to know that your code owns the slot.
    /// </remarks>
    bool IsHolding { get; }

    /// <summary>
    /// Gets the fencing token of the slot that this participant holds, or <see langword="null"/>
    /// when the participant holds no slot or the provider cannot supply a token.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The token is strictly larger than the token of each earlier acquisition of the same
    /// semaphore, by any holder, and it does not change while heartbeats renew the slot. A new
    /// acquisition after a release or after a lost slot has a new, larger token. The one exception:
    /// if the service reported a lost slot while its record in the store had not expired, the next
    /// acquisition renews that record and keeps its token. No other holder can have acquired a
    /// semaphore with <see cref="MaxCount"/> = 1 in between.
    /// </para>
    /// <para>
    /// Read the token immediately after <see cref="TryAcquireAsync"/> returned true or
    /// <c>WaitForSlotAsync</c> completed, keep the value, and send it with each write to the
    /// protected resource. Do not read this property again before each write: after the slot is
    /// lost and acquired again it returns the token of the new acquisition. A
    /// <see cref="SemaphoreAcquisition"/> from <see cref="AcquireScopeAsync"/> keeps the token of
    /// its own acquisition in <see cref="SemaphoreAcquisition.FencingToken"/>.
    /// </para>
    /// <para>
    /// The default implementation returns <see cref="SemaphoreStatus.FencingToken"/> of
    /// <see cref="CurrentStatus"/>.
    /// </para>
    /// </remarks>
    long? FencingToken => CurrentStatus.FencingToken;

    /// <summary>
    /// Gets the unique identifier of this participant.
    /// </summary>
    string HolderId { get; }

    /// <summary>
    /// Gets the name of the semaphore.
    /// </summary>
    string SemaphoreName { get; }

    /// <summary>
    /// Gets the maximum number of concurrent holders allowed.
    /// </summary>
    int MaxCount { get; }

    /// <summary>
    /// Starts the semaphore service.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    Task StartAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Stops the semaphore service and releases any held slot.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    Task StopAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Attempts to acquire a slot in the semaphore.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When <see cref="SemaphoreOptions.AutoStart"/> is false, a result of true makes the caller the
    /// owner of the slot until <see cref="ReleaseAsync"/> is called or the slot is lost. While the
    /// slot has an owner, each other call returns false, also when the semaphore has free slots:
    /// one service instance holds at most one slot. A second call by the same caller also returns
    /// false, because the service cannot identify callers.
    /// </para>
    /// <para>
    /// When <see cref="SemaphoreOptions.AutoStart"/> is true, the slot belongs to the service. The
    /// call returns true while the service holds its slot, for each caller and for each call.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>
    /// True if the caller got the slot; false if the semaphore is full or, when
    /// <see cref="SemaphoreOptions.AutoStart"/> is false, another caller in this process holds the slot.
    /// </returns>
    Task<bool> TryAcquireAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases the currently held slot, if any.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When <see cref="SemaphoreOptions.AutoStart"/> is false, the service does not acquire a slot
    /// again by itself after a release. When it is true, the service acquires a slot again after
    /// <see cref="SemaphoreOptions.AcquisitionInterval"/>.
    /// </para>
    /// <para>
    /// If no slot is held, the call does nothing. The call does not identify the caller: it releases
    /// the slot of the service instance, also when a different caller acquired it. Call it only from
    /// the code that acquired the slot, or use <see cref="AcquireScopeAsync"/>, where a scope
    /// releases only the slot that it acquired.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    Task ReleaseAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Attempts to acquire a slot and, on success, returns a disposable scope that releases the
    /// slot when disposed. Enables a scoped <c>await using</c> "acquire, do work, release" pattern.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When <see cref="SemaphoreOptions.AutoStart"/> is false, only one scope is open at a time for
    /// one service instance: while a caller holds the slot, the call returns <c>null</c>. A scope
    /// releases only the slot that it acquired. If that slot was released or lost before, disposing
    /// the scope does nothing, also when another caller holds the slot now. Disposing a scope more
    /// than one time releases the slot one time.
    /// </para>
    /// <para>
    /// When <see cref="SemaphoreOptions.AutoStart"/> is true, the slot belongs to the service. Each
    /// call returns a scope while the service holds its slot, and disposing a scope releases the slot
    /// of the service. Use <see cref="SemaphoreOptions.AutoStart"/> = false for scopes.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>
    /// A <see cref="SemaphoreAcquisition"/> if the caller got the slot; otherwise <c>null</c>.
    /// </returns>
    Task<SemaphoreAcquisition?> AcquireScopeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Waits until a slot is acquired or the operation is cancelled.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When <see cref="SemaphoreOptions.AutoStart"/> is false, this call makes the service try to
    /// acquire a slot every <see cref="SemaphoreOptions.AcquisitionInterval"/> until the wait ends.
    /// When the wait completes with success, the caller is the owner of the slot and must release it
    /// with <see cref="ReleaseAsync"/>. If another caller in this process holds the slot, the call
    /// waits until that caller releases it. When more than one caller waits, one of them gets the
    /// slot after each release; the order is not specified. Do not call this from code that already
    /// holds the slot: the service cannot identify callers, so that wait does not complete until
    /// the slot is released.
    /// </para>
    /// <para>
    /// When <see cref="SemaphoreOptions.AutoStart"/> is true, the wait completes when the service
    /// holds its slot, for each caller.
    /// </para>
    /// </remarks>
    /// <param name="timeout">The maximum time to wait for a slot.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>True if a slot was acquired; false if the timeout expired.</returns>
    /// <exception cref="ObjectDisposedException">
    /// The service is disposed or stopped, or it is stopped while the call waits.
    /// </exception>
    Task<bool> WaitForSlotAsync(TimeSpan timeout, CancellationToken cancellationToken = default);

    /// <summary>
    /// Waits until a slot is acquired or the operation is cancelled.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When <see cref="SemaphoreOptions.AutoStart"/> is false, this call makes the service try to
    /// acquire a slot every <see cref="SemaphoreOptions.AcquisitionInterval"/> until the wait ends.
    /// When the wait completes with success, the caller is the owner of the slot and must release it
    /// with <see cref="ReleaseAsync"/>. If another caller in this process holds the slot, the call
    /// waits until that caller releases it. When more than one caller waits, one of them gets the
    /// slot after each release; the order is not specified. Do not call this from code that already
    /// holds the slot: the service cannot identify callers, so that wait does not complete until
    /// the slot is released.
    /// </para>
    /// <para>
    /// When <see cref="SemaphoreOptions.AutoStart"/> is true, the wait completes when the service
    /// holds its slot, for each caller.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when a slot is acquired.</returns>
    /// <exception cref="ObjectDisposedException">
    /// The service is disposed or stopped, or it is stopped while the call waits.
    /// </exception>
    Task WaitForSlotAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets information about the current state of the semaphore.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>Information about the semaphore, or null if unavailable.</returns>
    Task<SemaphoreInfo?> GetSemaphoreInfoAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets an async enumerable of semaphore status changes.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the enumeration.</param>
    /// <returns>An async enumerable of status change events.</returns>
    IAsyncEnumerable<SemaphoreChangedEventArgs> GetStatusChangesAsync(CancellationToken cancellationToken = default);
}

