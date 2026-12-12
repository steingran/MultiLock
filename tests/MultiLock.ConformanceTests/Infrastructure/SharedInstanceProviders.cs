namespace MultiLock.ConformanceTests.Infrastructure;

/// <summary>
/// Lets several handles share one leader election provider whose state lives in the process,
/// so that the rules about several processes can run against the In-Memory provider.
/// </summary>
/// <remarks>
/// Disposing a handle does nothing, as if a process stopped without releasing its leadership.
/// The owner of the shared provider disposes it.
/// </remarks>
/// <param name="inner">The shared provider.</param>
internal sealed class SharedLeaderElectionProvider(ILeaderElectionProvider inner) : ILeaderElectionProvider
{
    public Task<bool> TryAcquireLeadershipAsync(string electionGroup, string participantId,
        IReadOnlyDictionary<string, string> metadata, TimeSpan lockTimeout, CancellationToken cancellationToken = default) =>
        inner.TryAcquireLeadershipAsync(electionGroup, participantId, metadata, lockTimeout, cancellationToken);

    public Task ReleaseLeadershipAsync(string electionGroup, string participantId, CancellationToken cancellationToken = default) =>
        inner.ReleaseLeadershipAsync(electionGroup, participantId, cancellationToken);

    public Task<bool> UpdateHeartbeatAsync(string electionGroup, string participantId,
        IReadOnlyDictionary<string, string> metadata, CancellationToken cancellationToken = default) =>
        inner.UpdateHeartbeatAsync(electionGroup, participantId, metadata, cancellationToken);

    public Task<LeaderInfo?> GetCurrentLeaderAsync(string electionGroup, CancellationToken cancellationToken = default) =>
        inner.GetCurrentLeaderAsync(electionGroup, cancellationToken);

    public Task<bool> IsLeaderAsync(string electionGroup, string participantId, CancellationToken cancellationToken = default) =>
        inner.IsLeaderAsync(electionGroup, participantId, cancellationToken);

    public Task<bool> HealthCheckAsync(CancellationToken cancellationToken = default) =>
        inner.HealthCheckAsync(cancellationToken);

    public void Dispose()
    {
    }
}

/// <summary>
/// Lets several handles share one semaphore provider whose state lives in the process, so that
/// the rules about several processes can run against the In-Memory provider.
/// </summary>
/// <remarks>
/// Disposing a handle does nothing, as if a process stopped without releasing its slot.
/// The owner of the shared provider disposes it.
/// </remarks>
/// <param name="inner">The shared provider.</param>
internal sealed class SharedSemaphoreProvider(IFencingTokenSemaphoreProvider inner) : IFencingTokenSemaphoreProvider
{
    public Task<bool> TryAcquireAsync(string semaphoreName, string holderId, int maxCount,
        IReadOnlyDictionary<string, string> metadata, TimeSpan slotTimeout, CancellationToken cancellationToken = default) =>
        inner.TryAcquireAsync(semaphoreName, holderId, maxCount, metadata, slotTimeout, cancellationToken);

    public Task<SemaphoreAcquireResult> TryAcquireWithFencingTokenAsync(string semaphoreName, string holderId, int maxCount,
        IReadOnlyDictionary<string, string> metadata, TimeSpan slotTimeout, CancellationToken cancellationToken = default) =>
        inner.TryAcquireWithFencingTokenAsync(semaphoreName, holderId, maxCount, metadata, slotTimeout, cancellationToken);

    public Task ReleaseAsync(string semaphoreName, string holderId, CancellationToken cancellationToken = default) =>
        inner.ReleaseAsync(semaphoreName, holderId, cancellationToken);

    public Task<bool> UpdateHeartbeatAsync(string semaphoreName, string holderId,
        IReadOnlyDictionary<string, string> metadata, CancellationToken cancellationToken = default) =>
        inner.UpdateHeartbeatAsync(semaphoreName, holderId, metadata, cancellationToken);

    public Task<int> GetCurrentCountAsync(string semaphoreName, TimeSpan slotTimeout, CancellationToken cancellationToken = default) =>
        inner.GetCurrentCountAsync(semaphoreName, slotTimeout, cancellationToken);

    public Task<IReadOnlyList<SemaphoreHolder>> GetHoldersAsync(string semaphoreName, CancellationToken cancellationToken = default) =>
        inner.GetHoldersAsync(semaphoreName, cancellationToken);

    public Task<bool> IsHoldingAsync(string semaphoreName, string holderId, CancellationToken cancellationToken = default) =>
        inner.IsHoldingAsync(semaphoreName, holderId, cancellationToken);

    public Task<bool> HealthCheckAsync(CancellationToken cancellationToken = default) =>
        inner.HealthCheckAsync(cancellationToken);

    public void Dispose()
    {
    }
}
