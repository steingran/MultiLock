namespace MultiLock;

/// <summary>
/// Represents the result of an attempt to acquire leadership, as returned by
/// <see cref="ILeaderElectionService.TryAcquireLeadershipWithResultAsync"/>.
/// </summary>
public sealed class LeadershipAcquisitionResult
{
    private LeadershipAcquisitionResult(
        LeadershipAcquisitionStatus status,
        LeaderInfo? currentLeader,
        Exception? error)
    {
        Status = status;
        CurrentLeader = currentLeader;
        Error = error;
    }

    /// <summary>
    /// Gets the outcome of the attempt.
    /// </summary>
    public LeadershipAcquisitionStatus Status { get; }

    /// <summary>
    /// Gets a value indicating whether this instance holds leadership after the attempt.
    /// </summary>
    public bool IsAcquired => Status == LeadershipAcquisitionStatus.Acquired;

    /// <summary>
    /// Gets information about the current leader, if known.
    /// </summary>
    /// <remarks>
    /// When <see cref="Status"/> is <see cref="LeadershipAcquisitionStatus.Acquired"/>, this describes this instance.
    /// When it is <see cref="LeadershipAcquisitionStatus.HeldByOther"/>, this is the leader the provider reported,
    /// or <c>null</c> if the provider did not report one (for example, the lease expired between the two calls).
    /// When it is <see cref="LeadershipAcquisitionStatus.Failed"/>, this is always <c>null</c>.
    /// </remarks>
    public LeaderInfo? CurrentLeader { get; }

    /// <summary>
    /// Gets the exception that caused the attempt to fail, when <see cref="Status"/> is
    /// <see cref="LeadershipAcquisitionStatus.Failed"/>; otherwise <c>null</c>.
    /// </summary>
    public Exception? Error { get; }

    /// <summary>
    /// Creates a result indicating that this instance acquired leadership.
    /// </summary>
    /// <param name="leaderInfo">Information about this instance as the leader.</param>
    /// <returns>A result with status <see cref="LeadershipAcquisitionStatus.Acquired"/>.</returns>
    public static LeadershipAcquisitionResult Acquired(LeaderInfo leaderInfo)
    {
        ArgumentNullException.ThrowIfNull(leaderInfo);
        return new LeadershipAcquisitionResult(LeadershipAcquisitionStatus.Acquired, leaderInfo, null);
    }

    /// <summary>
    /// Creates a result indicating that leadership is held by another participant.
    /// </summary>
    /// <param name="currentLeader">Information about the current leader, if known.</param>
    /// <returns>A result with status <see cref="LeadershipAcquisitionStatus.HeldByOther"/>.</returns>
    public static LeadershipAcquisitionResult HeldByOther(LeaderInfo? currentLeader = null)
    {
        return new LeadershipAcquisitionResult(LeadershipAcquisitionStatus.HeldByOther, currentLeader, null);
    }

    /// <summary>
    /// Creates a result indicating that the attempt failed because of an error.
    /// </summary>
    /// <param name="error">The exception that caused the failure.</param>
    /// <returns>A result with status <see cref="LeadershipAcquisitionStatus.Failed"/>.</returns>
    public static LeadershipAcquisitionResult Failed(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new LeadershipAcquisitionResult(LeadershipAcquisitionStatus.Failed, null, error);
    }
}
