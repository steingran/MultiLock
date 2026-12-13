using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

/// <summary>
/// Tests for <see cref="LeaderElectionOptions.AutoStart"/> and the "participating in the election" model (issue #161).
/// </summary>
/// <remarks>
/// With <c>AutoStart = true</c>, <see cref="LeaderElectionService.StartAsync"/> makes the instance participate:
/// it retries acquisition on the election interval, also after leadership is lost or released.
/// With <c>AutoStart = false</c>, only the application acquires leadership, by calling
/// <see cref="LeaderElectionService.TryAcquireLeadershipAsync"/>; the service keeps that leadership with
/// heartbeats but never tries again by itself.
/// The service runs on a fake clock, so every test controls exactly how many ticks run.
/// </remarks>
public class AutoStartTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(20);

    // Long enough for many ticks at Interval.
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(300);

    private readonly FakeTimeProvider clock = new();

    [Fact]
    public async Task StartAsync_WithAutoStartFalse_DoesNotCallProviderOrStartTicks()
    {
        // Arrange
        var provider = new CountingProvider();
        await using LeaderElectionService service = CreateService(provider, autoStart: false);

        // Act
        await service.StartAsync();
        clock.Advance(Settle);

        // Assert
        service.LeaseLoop.IsRunning.ShouldBeFalse();
        provider.AcquireCount.ShouldBe(0);
        provider.HeartbeatCount.ShouldBe(0);
        provider.GetLeaderCount.ShouldBe(0);
        service.IsLeader.ShouldBeFalse();
    }

    [Fact]
    public async Task StartAsync_WithAutoStartTrue_AcquiresLeadership()
    {
        // Arrange
        var provider = new CountingProvider();
        await using LeaderElectionService service = CreateService(provider, autoStart: true);

        // Act
        await service.StartAsync();

        // Assert
        provider.AcquireCount.ShouldBe(1);
        service.IsLeader.ShouldBeTrue();
    }

    [Fact]
    public async Task TryAcquireLeadershipAsync_WithAutoStartFalse_KeepsLeadershipWithHeartbeats()
    {
        // Arrange
        var provider = new CountingProvider();
        await using LeaderElectionService service = CreateService(provider, autoStart: false);
        await service.StartAsync();

        // Act
        bool acquired = await service.TryAcquireLeadershipAsync();

        // Assert
        acquired.ShouldBeTrue();
        await clock.RunTicksAsync(service.LeaseLoop, Interval, ticks: 3);
        provider.HeartbeatCount.ShouldBe(3);
        service.IsLeader.ShouldBeTrue();
        provider.AcquireCount.ShouldBe(1);
    }

    [Fact]
    public async Task HeartbeatFailure_WithAutoStartFalse_DoesNotRejoinElection()
    {
        // Arrange
        var provider = new CountingProvider();
        await using LeaderElectionService service = CreateService(provider, autoStart: false);
        await service.StartAsync();
        (await service.TryAcquireLeadershipAsync()).ShouldBeTrue();

        // Act - the next heartbeat fails, so leadership is lost
        provider.HeartbeatSucceeds = false;
        await clock.AdvanceAndWaitForTickAsync(service.LeaseLoop, Interval);
        service.IsLeader.ShouldBeFalse();
        int heartbeatsAfterLoss = provider.HeartbeatCount;
        clock.Advance(Settle);

        // Assert - no new acquisition attempt and no more heartbeats
        service.LeaseLoop.IsRunning.ShouldBeFalse();
        provider.AcquireCount.ShouldBe(1);
        provider.HeartbeatCount.ShouldBe(heartbeatsAfterLoss);
        service.IsLeader.ShouldBeFalse();
    }

    [Fact]
    public async Task HeartbeatFailure_WithAutoStartFalse_ManualAcquireAfterLossWorks()
    {
        // Arrange
        var provider = new CountingProvider();
        await using LeaderElectionService service = CreateService(provider, autoStart: false);
        await service.StartAsync();
        (await service.TryAcquireLeadershipAsync()).ShouldBeTrue();
        provider.HeartbeatSucceeds = false;
        await clock.AdvanceAndWaitForTickAsync(service.LeaseLoop, Interval);
        service.IsLeader.ShouldBeFalse();

        // Act
        provider.HeartbeatSucceeds = true;
        bool reacquired = await service.TryAcquireLeadershipAsync();

        // Assert
        reacquired.ShouldBeTrue();
        service.IsLeader.ShouldBeTrue();
        int heartbeatsAfterReacquire = provider.HeartbeatCount;
        await clock.RunTicksAsync(service.LeaseLoop, Interval, ticks: 3);
        provider.HeartbeatCount.ShouldBe(heartbeatsAfterReacquire + 3);
    }

    [Fact]
    public async Task HeartbeatFailure_WithAutoStartTrue_RejoinsElection()
    {
        // Arrange
        var provider = new CountingProvider();
        await using LeaderElectionService service = CreateService(provider, autoStart: true);
        await service.StartAsync();
        service.IsLeader.ShouldBeTrue();

        // Act - leadership is lost, and the provider refuses acquisition for now
        provider.AcquireSucceeds = false;
        provider.HeartbeatSucceeds = false;
        await clock.AdvanceAndWaitForTickAsync(service.LeaseLoop, Interval);
        service.IsLeader.ShouldBeFalse();

        // Assert - the election ticks keep trying: one attempt per tick, after the one in StartAsync
        await clock.RunTicksAsync(service.LeaseLoop, Interval, ticks: 3);
        provider.AcquireCount.ShouldBe(1 + 3);

        // And it takes leadership again once the provider allows it
        provider.HeartbeatSucceeds = true;
        provider.AcquireSucceeds = true;
        await clock.AdvanceAndWaitForTickAsync(service.LeaseLoop, Interval);
        service.IsLeader.ShouldBeTrue();
    }

    [Fact]
    public async Task TryAcquireLeadershipAsync_FailureWithAutoStartFalse_DoesNotRetry()
    {
        // Arrange
        var provider = new CountingProvider { AcquireSucceeds = false };
        await using LeaderElectionService service = CreateService(provider, autoStart: false);
        await service.StartAsync();

        // Act
        bool acquired = await service.TryAcquireLeadershipAsync();
        clock.Advance(Settle);

        // Assert
        acquired.ShouldBeFalse();
        service.LeaseLoop.IsRunning.ShouldBeFalse();
        provider.AcquireCount.ShouldBe(1);
    }

    [Fact]
    public async Task TryAcquireLeadershipAsync_FailureWithAutoStartTrue_KeepsRetrying()
    {
        // Arrange
        var provider = new CountingProvider { AcquireSucceeds = false };
        await using LeaderElectionService service = CreateService(provider, autoStart: true);
        await service.StartAsync();

        // Act
        bool acquired = await service.TryAcquireLeadershipAsync();

        // Assert: one attempt in StartAsync, one in TryAcquireLeadershipAsync, then one per election tick
        acquired.ShouldBeFalse();
        await clock.RunTicksAsync(service.LeaseLoop, Interval, ticks: 3);
        provider.AcquireCount.ShouldBe(2 + 3);
    }

    [Fact]
    public async Task TryAcquireLeadershipWithResultAsync_FailureWithAutoStartFalse_DoesNotRetry()
    {
        // Arrange
        var provider = new CountingProvider { AcquireSucceeds = false };
        await using LeaderElectionService service = CreateService(provider, autoStart: false);
        await service.StartAsync();

        // Act
        LeadershipAcquisitionResult result = await service.TryAcquireLeadershipWithResultAsync();
        clock.Advance(Settle);

        // Assert
        result.Status.ShouldBe(LeadershipAcquisitionStatus.HeldByOther);
        service.LeaseLoop.IsRunning.ShouldBeFalse();
        provider.AcquireCount.ShouldBe(1);
    }

    [Fact]
    public async Task TryAcquireLeadershipWithResultAsync_FailureWithAutoStartTrue_KeepsRetrying()
    {
        // Arrange
        var provider = new CountingProvider { AcquireSucceeds = false };
        await using LeaderElectionService service = CreateService(provider, autoStart: true);
        await service.StartAsync();

        // Act
        LeadershipAcquisitionResult result = await service.TryAcquireLeadershipWithResultAsync();

        // Assert: one attempt in StartAsync, one in TryAcquireLeadershipWithResultAsync, then one per election tick
        result.Status.ShouldBe(LeadershipAcquisitionStatus.HeldByOther);
        await clock.RunTicksAsync(service.LeaseLoop, Interval, ticks: 3);
        provider.AcquireCount.ShouldBe(2 + 3);
    }

    [Fact]
    public async Task TryAcquireLeadershipWithResultAsync_RefusedWhileParticipatingLeader_KeepsRetrying()
    {
        // Arrange: a participating leader sends heartbeats and makes no election attempts.
        var provider = new CountingProvider { AcquireSucceeds = true };
        await using LeaderElectionService service = CreateService(provider, autoStart: true);
        await service.StartAsync();
        service.IsLeader.ShouldBeTrue();
        provider.AcquireSucceeds = false;

        // Act
        LeadershipAcquisitionResult result = await service.TryAcquireLeadershipWithResultAsync();
        int countAfterAttempt = provider.AcquireCount;

        // Assert: the instance is no longer leader and keeps retrying on the election interval.
        result.Status.ShouldBe(LeadershipAcquisitionStatus.HeldByOther);
        service.IsLeader.ShouldBeFalse();
        await clock.RunTicksAsync(service.LeaseLoop, Interval, ticks: 3);
        provider.AcquireCount.ShouldBe(countAfterAttempt + 3);
    }

    [Fact]
    public async Task ReleaseLeadershipAsync_WithAutoStartFalse_DoesNotRejoinElection()
    {
        // Arrange
        var provider = new CountingProvider();
        await using LeaderElectionService service = CreateService(provider, autoStart: false);
        await service.StartAsync();
        (await service.TryAcquireLeadershipAsync()).ShouldBeTrue();

        // Act
        await service.ReleaseLeadershipAsync();
        int heartbeatsAfterRelease = provider.HeartbeatCount;
        clock.Advance(Settle);

        // Assert
        service.LeaseLoop.IsRunning.ShouldBeFalse();
        service.IsLeader.ShouldBeFalse();
        provider.AcquireCount.ShouldBe(1);
        provider.HeartbeatCount.ShouldBe(heartbeatsAfterRelease);
    }

    [Fact]
    public async Task ReleaseLeadershipAsync_WithAutoStartTrue_RejoinsElection()
    {
        // Arrange
        var provider = new CountingProvider();
        await using LeaderElectionService service = CreateService(provider, autoStart: true);
        await service.StartAsync();
        service.IsLeader.ShouldBeTrue();

        // Act
        await service.ReleaseLeadershipAsync();

        // Assert - the next election tick acquires leadership again
        await clock.AdvanceAndWaitForTickAsync(service.LeaseLoop, Interval);
        provider.AcquireCount.ShouldBe(2);
        service.IsLeader.ShouldBeTrue();
    }

    [Fact]
    public async Task StopAsync_WithAutoStartTrue_StopsParticipating()
    {
        // Arrange
        var provider = new CountingProvider { AcquireSucceeds = false };
        await using LeaderElectionService service = CreateService(provider, autoStart: true);
        await service.StartAsync();

        // Act
        await service.StopAsync();
        bool acquired = await service.TryAcquireLeadershipAsync();
        int acquiresAfterStop = provider.AcquireCount;
        clock.Advance(Settle);

        // Assert - a failed manual attempt after stop does not start election attempts again
        acquired.ShouldBeFalse();
        service.LeaseLoop.IsRunning.ShouldBeFalse();
        provider.AcquireCount.ShouldBe(acquiresAfterStop);
    }

    private LeaderElectionService CreateService(ILeaderElectionProvider provider, bool autoStart)
    {
        var options = new LeaderElectionOptions
        {
            ElectionGroup = "auto-start",
            HeartbeatInterval = Interval,
            ElectionInterval = Interval,
            AutoStart = autoStart
        };

        return TestHelpers.CreateLeaderElectionService(provider, options, clock);
    }

    /// <summary>
    /// A provider that counts calls. Acquisition and heartbeats succeed unless switched off.
    /// </summary>
    private sealed class CountingProvider : ILeaderElectionProvider
    {
        private int acquireCount;
        private int heartbeatCount;
        private int getLeaderCount;
        private volatile bool acquireSucceeds = true;
        private volatile bool heartbeatSucceeds = true;

        public int AcquireCount => Volatile.Read(ref acquireCount);

        public int HeartbeatCount => Volatile.Read(ref heartbeatCount);

        public int GetLeaderCount => Volatile.Read(ref getLeaderCount);

        public bool AcquireSucceeds
        {
            get => acquireSucceeds;
            set => acquireSucceeds = value;
        }

        public bool HeartbeatSucceeds
        {
            get => heartbeatSucceeds;
            set => heartbeatSucceeds = value;
        }

        public Task<bool> TryAcquireLeadershipAsync(
            string electionGroup,
            string participantId,
            IReadOnlyDictionary<string, string> metadata,
            TimeSpan lockTimeout,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref acquireCount);
            return Task.FromResult(AcquireSucceeds);
        }

        public Task ReleaseLeadershipAsync(
            string electionGroup,
            string participantId,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<bool> UpdateHeartbeatAsync(
            string electionGroup,
            string participantId,
            IReadOnlyDictionary<string, string> metadata,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref heartbeatCount);
            return Task.FromResult(HeartbeatSucceeds);
        }

        public Task<LeaderInfo?> GetCurrentLeaderAsync(
            string electionGroup,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref getLeaderCount);
            return Task.FromResult<LeaderInfo?>(null);
        }

        public Task<bool> IsLeaderAsync(
            string electionGroup,
            string participantId,
            CancellationToken cancellationToken = default) => Task.FromResult(false);

        public Task<bool> HealthCheckAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

        public void Dispose()
        {
        }
    }
}
