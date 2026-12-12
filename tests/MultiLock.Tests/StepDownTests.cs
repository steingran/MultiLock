using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MultiLock.InMemory;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

/// <summary>
/// Tests for <see cref="LeaderElectionService.StepDownAsync"/> and for when
/// <see cref="LeaderElectionService.ReleaseLeadershipAsync"/> rejoins the election (issue #162).
/// The service and the provider run on a fake clock, so no test waits for real time to pass.
/// </summary>
public class StepDownTests
{
    private static readonly TimeSpan ElectionInterval = TimeSpan.FromMilliseconds(50);

    // Long enough for many election ticks.
    private static readonly TimeSpan IdlePeriod = TimeSpan.FromMilliseconds(500);

    private readonly FakeTimeProvider clock = new();

    [Fact]
    public async Task StepDownAsync_WhenLeader_ReleasesAndDoesNotReacquireOnLaterTicks()
    {
        // Arrange
        var provider = new CountingProvider(clock);
        await using LeaderElectionService service = CreateService(provider, autoStart: true);
        await service.StartAsync();
        service.IsLeader.ShouldBeTrue();

        // Act
        await service.StepDownAsync();
        int attemptsAfterStepDown = provider.AcquireAttempts;

        // The lock is free, so the instance would take it on the next tick if it were still in the election.
        service.LeaseLoop.IsRunning.ShouldBeFalse("StepDownAsync should stop the election ticks");
        clock.Advance(IdlePeriod);

        // Assert
        service.IsLeader.ShouldBeFalse();
        (await provider.GetCurrentLeaderAsync(ElectionGroupName)).ShouldBeNull();
        provider.AcquireAttempts.ShouldBe(attemptsAfterStepDown, "no election tick should run after StepDownAsync");
    }

    [Fact]
    public async Task StepDownAsync_WhenFollower_StopsTakingPartInTheElection()
    {
        // Arrange: another participant holds the lock, so this instance is a follower.
        var provider = new CountingProvider(clock);
        (await provider.TryAcquireLeadershipAsync(
            ElectionGroupName, "other", new Dictionary<string, string>(), TimeSpan.FromMinutes(5))).ShouldBeTrue();

        await using LeaderElectionService service = CreateService(provider, autoStart: true);
        await service.StartAsync();
        service.IsLeader.ShouldBeFalse();

        // Act
        await service.StepDownAsync();
        int attemptsAfterStepDown = provider.AcquireAttempts;

        // The lock becomes free.
        await provider.ReleaseLeadershipAsync(ElectionGroupName, "other");
        service.LeaseLoop.IsRunning.ShouldBeFalse("StepDownAsync should stop the election ticks");
        clock.Advance(IdlePeriod);

        // Assert
        service.IsLeader.ShouldBeFalse();
        provider.AcquireAttempts.ShouldBe(attemptsAfterStepDown, "no election tick should run after StepDownAsync");
    }

    [Fact]
    public async Task StepDownAsync_ThenTryAcquireAndRelease_DoesNotRejoinTheElection()
    {
        // Arrange
        var provider = new CountingProvider(clock);
        await using LeaderElectionService service = CreateService(provider, autoStart: true);
        await service.StartAsync();
        await service.StepDownAsync();

        // Act: take the lock once, do the work, release.
        (await service.TryAcquireLeadershipAsync()).ShouldBeTrue();
        await service.ReleaseLeadershipAsync();
        int attemptsAfterRelease = provider.AcquireAttempts;

        service.LeaseLoop.IsRunning.ShouldBeFalse("the instance should not rejoin the election");
        clock.Advance(IdlePeriod);

        // Assert
        service.IsLeader.ShouldBeFalse();
        provider.AcquireAttempts.ShouldBe(attemptsAfterRelease, "the instance should not rejoin the election");
    }

    [Fact]
    public async Task StepDownAsync_ThenStartAsync_RejoinsTheElection()
    {
        // Arrange
        var provider = new CountingProvider(clock);
        await using LeaderElectionService service = CreateService(provider, autoStart: true);
        await service.StartAsync();
        await service.StepDownAsync();
        service.IsLeader.ShouldBeFalse();

        // Act
        await service.StartAsync();

        // Assert
        service.IsLeader.ShouldBeTrue();

        // A later release rejoins the election again: the next election tick takes leadership.
        await service.ReleaseLeadershipAsync();
        await clock.AdvanceAndWaitForTickAsync(service.LeaseLoop, ElectionInterval);
        service.IsLeader.ShouldBeTrue();
    }

    [Fact]
    public async Task ReleaseLeadershipAsync_WithAutoStart_RejoinsTheElection()
    {
        // Arrange
        var provider = new CountingProvider(clock);
        await using LeaderElectionService service = CreateService(provider, autoStart: true);
        await service.StartAsync();
        service.IsLeader.ShouldBeTrue();

        // Act
        await service.ReleaseLeadershipAsync();
        service.IsLeader.ShouldBeFalse();

        // Assert: the lock is free, so the instance takes leadership again on the next election tick.
        await clock.AdvanceAndWaitForTickAsync(service.LeaseLoop, ElectionInterval);
        service.IsLeader.ShouldBeTrue();
    }

    [Fact]
    public async Task ReleaseLeadershipAsync_WithoutStartAsync_DoesNotRejoinTheElection()
    {
        // Arrange: drive acquisition manually, without StartAsync.
        var provider = new CountingProvider(clock);
        await using LeaderElectionService service = CreateService(provider, autoStart: false);
        (await service.TryAcquireLeadershipAsync()).ShouldBeTrue();

        // Act
        await service.ReleaseLeadershipAsync();
        int attemptsAfterRelease = provider.AcquireAttempts;

        service.LeaseLoop.IsRunning.ShouldBeFalse("the instance should not rejoin the election");
        clock.Advance(IdlePeriod);

        // Assert
        service.IsLeader.ShouldBeFalse();
        (await provider.GetCurrentLeaderAsync(ElectionGroupName)).ShouldBeNull();
        provider.AcquireAttempts.ShouldBe(attemptsAfterRelease, "the instance should not rejoin the election");
    }

    [Fact]
    public async Task StepDownAsync_WhenNotStarted_DoesNothing()
    {
        // Arrange
        var provider = new CountingProvider(clock);
        await using LeaderElectionService service = CreateService(provider, autoStart: false);

        // Act
        await service.StepDownAsync();

        // Assert
        service.IsLeader.ShouldBeFalse();
        provider.AcquireAttempts.ShouldBe(0);
    }

    [Fact]
    public async Task StepDownAsync_AfterDispose_ThrowsObjectDisposedException()
    {
        // Arrange
        var provider = new CountingProvider(clock);
        LeaderElectionService service = CreateService(provider, autoStart: false);
        await service.DisposeAsync();

        // Act & Assert
        await Should.ThrowAsync<ObjectDisposedException>(() => service.StepDownAsync());
    }

    private const string ElectionGroupName = "step-down-tests";

    private LeaderElectionService CreateService(ILeaderElectionProvider provider, bool autoStart)
    {
        var options = new LeaderElectionOptions
        {
            ElectionGroup = ElectionGroupName,
            HeartbeatInterval = TimeSpan.FromMilliseconds(100),
            ElectionInterval = ElectionInterval,
            AutoStart = autoStart
        };

        return TestHelpers.CreateLeaderElectionService(provider, options, clock);
    }

    /// <summary>
    /// An in-memory provider that counts calls to <see cref="TryAcquireLeadershipAsync"/>.
    /// </summary>
    private sealed class CountingProvider(TimeProvider clock) : ILeaderElectionProvider
    {
        private readonly InMemoryLeaderElectionProvider inner = new(NullLogger<InMemoryLeaderElectionProvider>.Instance, clock);
        private int acquireAttempts;

        public int AcquireAttempts => Volatile.Read(ref acquireAttempts);

        public Task<bool> TryAcquireLeadershipAsync(
            string electionGroup,
            string participantId,
            IReadOnlyDictionary<string, string> metadata,
            TimeSpan lockTimeout,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref acquireAttempts);
            return inner.TryAcquireLeadershipAsync(electionGroup, participantId, metadata, lockTimeout, cancellationToken);
        }

        public Task ReleaseLeadershipAsync(string electionGroup, string participantId, CancellationToken cancellationToken = default)
            => inner.ReleaseLeadershipAsync(electionGroup, participantId, cancellationToken);

        public Task<bool> UpdateHeartbeatAsync(
            string electionGroup,
            string participantId,
            IReadOnlyDictionary<string, string> metadata,
            CancellationToken cancellationToken = default)
            => inner.UpdateHeartbeatAsync(electionGroup, participantId, metadata, cancellationToken);

        public Task<LeaderInfo?> GetCurrentLeaderAsync(string electionGroup, CancellationToken cancellationToken = default)
            => inner.GetCurrentLeaderAsync(electionGroup, cancellationToken);

        public Task<bool> IsLeaderAsync(string electionGroup, string participantId, CancellationToken cancellationToken = default)
            => inner.IsLeaderAsync(electionGroup, participantId, cancellationToken);

        public Task<bool> HealthCheckAsync(CancellationToken cancellationToken = default)
            => inner.HealthCheckAsync(cancellationToken);

        public void Dispose() => inner.Dispose();
    }
}
