namespace MultiLock;

/// <summary>
/// Describes the outcome of an attempt to acquire leadership.
/// </summary>
public enum LeadershipAcquisitionStatus
{
    /// <summary>
    /// This instance acquired leadership, or already held it and renewed it.
    /// </summary>
    Acquired = 0,

    /// <summary>
    /// The provider answered, and leadership is held by another participant.
    /// </summary>
    HeldByOther = 1,

    /// <summary>
    /// The attempt failed because of an error, for example the provider could not reach its backend.
    /// It is not known whether another participant holds leadership.
    /// </summary>
    Failed = 2
}
