namespace MultiLock;

/// <summary>
/// Defines the contract for a leader election service that manages the election process and leadership lifecycle.
/// </summary>
public interface ILeaderElectionService : IDisposable
{
    /// <summary>
    /// Gets the current leadership status of this instance.
    /// </summary>
    LeadershipStatus CurrentStatus { get; }

    /// <summary>
    /// Gets a value indicating whether this instance is currently the leader.
    /// </summary>
    bool IsLeader { get; }

    /// <summary>
    /// Gets the unique identifier of this participant in the election.
    /// </summary>
    string ParticipantId { get; }

    /// <summary>
    /// Starts the leader election process.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    /// <remarks>
    /// When <see cref="LeaderElectionOptions.AutoStart"/> is <c>true</c>, this instance starts to participate in the
    /// election: it tries to acquire leadership now and retries on the election interval, also after leadership is
    /// lost or released. When it is <c>false</c>, this method does not contact the provider and starts no timer;
    /// call <see cref="TryAcquireLeadershipAsync"/> to take leadership.
    /// </remarks>
    Task StartAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Stops the leader election process and releases leadership if currently held.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    /// <remarks>After this call the instance no longer participates in the election.</remarks>
    Task StopAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Attempts to acquire leadership immediately.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>
    /// A task that represents the asynchronous operation. The task result contains a value indicating
    /// whether leadership was successfully acquired.
    /// </returns>
    /// <remarks>
    /// When leadership is acquired, the service sends heartbeats to keep it. This method does not make the
    /// instance participate in the election. When the attempt fails, the service retries on the election
    /// interval only if <see cref="StartAsync"/> started the election (<see cref="LeaderElectionOptions.AutoStart"/>
    /// is <c>true</c>). With <see cref="LeaderElectionOptions.AutoStart"/> set to <c>false</c>, the instance stays
    /// idle after a failed attempt, or after leadership is lost or released, until this method is called again.
    /// </remarks>
    Task<bool> TryAcquireLeadershipAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases leadership if currently held by this instance. The instance stays in the election.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    /// <remarks>
    /// After the release, the service retries acquisition on the election interval only if this instance
    /// participates in the election (<see cref="LeaderElectionOptions.AutoStart"/> is <c>true</c> and
    /// <see cref="StartAsync"/> was called).
    /// After <see cref="StepDownAsync"/>, the instance does not participate until <see cref="StartAsync"/> is called again,
    /// so a release does not rejoin the election. To leave the election, use <see cref="StepDownAsync"/> instead.
    /// </remarks>
    Task ReleaseLeadershipAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases leadership if currently held by this instance, and stops taking part in the election.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    /// <remarks>
    /// <para>
    /// After this call, the instance does not try to take leadership on its own, even when no other instance is
    /// the leader. It stays idle until you call <see cref="TryAcquireLeadershipAsync"/> (one attempt) or start the
    /// service again with <see cref="StartAsync"/> (which rejoins the election only when
    /// <see cref="LeaderElectionOptions.AutoStart"/> is <c>true</c>).
    /// </para>
    /// <para>
    /// To use the service as a lock for a job that must run on only one instance ("take the lock, do the work,
    /// release"), set <see cref="LeaderElectionOptions.AutoStart"/> to <c>false</c>, call
    /// <see cref="TryAcquireLeadershipAsync"/>, do the work if it returns <c>true</c>, and then call
    /// <see cref="ReleaseLeadershipAsync"/> or <see cref="StepDownAsync"/>.
    /// When <see cref="LeaderElectionOptions.AutoStart"/> is <c>true</c>, call <see cref="StepDownAsync"/> to release,
    /// because <see cref="ReleaseLeadershipAsync"/> rejoins the election.
    /// </para>
    /// </remarks>
    Task StepDownAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets information about the current leader.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>
    /// A task that represents the asynchronous operation. The task result contains information about
    /// the current leader, or null if no leader is currently elected.
    /// </returns>
    Task<LeaderInfo?> GetCurrentLeaderAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Waits until this instance becomes the leader or the operation is cancelled.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    Task WaitForLeadershipAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Waits until a leader is elected (not necessarily this instance) or the operation is cancelled.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>
    /// A task that represents the asynchronous operation. The task result contains information about
    /// the elected leader.
    /// </returns>
    Task<LeaderInfo> WaitForLeaderAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets an async enumerable stream of all leadership change events.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the enumeration.</param>
    /// <returns>
    /// An async enumerable that yields leadership change events as they occur.
    /// The enumeration will continue until the service is disposed or the cancellation token is triggered.
    /// </returns>
    IAsyncEnumerable<LeadershipChangedEventArgs> GetLeadershipChangesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets an async enumerable stream of filtered leadership change events.
    /// </summary>
    /// <param name="eventTypes">The types of events to include in the stream.</param>
    /// <param name="cancellationToken">A token to cancel the enumeration.</param>
    /// <returns>
    /// An async enumerable that yields filtered leadership change events as they occur.
    /// The enumeration will continue until the service is disposed or the cancellation token is triggered.
    /// </returns>
    IAsyncEnumerable<LeadershipChangedEventArgs> GetLeadershipChangesAsync(
        LeadershipEventType eventTypes,
        CancellationToken cancellationToken = default);
}
