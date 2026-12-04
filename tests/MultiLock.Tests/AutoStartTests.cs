using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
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
/// </remarks>
public class AutoStartTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(20);

    // Long enough for many timer ticks at Interval.
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(300);

    [Fact]
    public async Task StartAsync_WithAutoStartFalse_DoesNotCallProviderOrStartTimers()
    {
        // Arrange
        var provider = new CountingProvider();
        await using LeaderElectionService service = CreateService(provider, autoStart: false);

        // Act
        await service.StartAsync();
        await Task.Delay(Settle);

        // Assert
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
        await TestHelpers.WaitForConditionAsync(() => provider.HeartbeatCount >= 3, TimeSpan.FromSeconds(5), CancellationToken.None);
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
        await TestHelpers.WaitForConditionAsync(() => !service.IsLeader, TimeSpan.FromSeconds(5), CancellationToken.None);
        int heartbeatsAfterLoss = provider.HeartbeatCount;
        await Task.Delay(Settle);

        // Assert - no new acquisition attempt and no more heartbeats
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
        await TestHelpers.WaitForConditionAsync(() => !service.IsLeader, TimeSpan.FromSeconds(5), CancellationToken.None);

        // Act
        provider.HeartbeatSucceeds = true;
        bool reacquired = await service.TryAcquireLeadershipAsync();

        // Assert
        reacquired.ShouldBeTrue();
        service.IsLeader.ShouldBeTrue();
        int heartbeatsAfterReacquire = provider.HeartbeatCount;
        await TestHelpers.WaitForConditionAsync(
            () => provider.HeartbeatCount >= heartbeatsAfterReacquire + 3, TimeSpan.FromSeconds(5), CancellationToken.None);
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
        await TestHelpers.WaitForConditionAsync(() => !service.IsLeader, TimeSpan.FromSeconds(5), CancellationToken.None);

        // Assert - the election timer keeps trying
        await TestHelpers.WaitForConditionAsync(() => provider.AcquireCount >= 3, TimeSpan.FromSeconds(5), CancellationToken.None);

        // And it takes leadership again once the provider allows it
        provider.HeartbeatSucceeds = true;
        provider.AcquireSucceeds = true;
        await TestHelpers.WaitForConditionAsync(() => service.IsLeader, TimeSpan.FromSeconds(5), CancellationToken.None);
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
        await Task.Delay(Settle);

        // Assert
        acquired.ShouldBeFalse();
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

        // Assert
        acquired.ShouldBeFalse();
        await TestHelpers.WaitForConditionAsync(() => provider.AcquireCount >= 5, TimeSpan.FromSeconds(5), CancellationToken.None);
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
        await Task.Delay(Settle);

        // Assert
        result.Status.ShouldBe(LeadershipAcquisitionStatus.HeldByOther);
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

        // Assert
        result.Status.ShouldBe(LeadershipAcquisitionStatus.HeldByOther);
        await TestHelpers.WaitForConditionAsync(() => provider.AcquireCount >= 5, TimeSpan.FromSeconds(5), CancellationToken.None);
    }

    [Fact]
    public async Task TryAcquireLeadershipWithResultAsync_RefusedWhileParticipatingLeader_StartsElectionTimer()
    {
        // Arrange: a participating leader has no election timer running.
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
        await TestHelpers.WaitForConditionAsync(
            () => provider.AcquireCount >= countAfterAttempt + 3, TimeSpan.FromSeconds(5), CancellationToken.None);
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
        await Task.Delay(Settle);

        // Assert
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

        // Assert - the election timer acquires leadership again
        await TestHelpers.WaitForConditionAsync(() => provider.AcquireCount >= 2, TimeSpan.FromSeconds(5), CancellationToken.None);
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
        await Task.Delay(Settle);

        // Assert - a failed manual attempt after stop does not restart the election timer
        acquired.ShouldBeFalse();
        provider.AcquireCount.ShouldBe(acquiresAfterStop);
    }

    private static LeaderElectionService CreateService(ILeaderElectionProvider provider, bool autoStart)
    {
        var options = new LeaderElectionOptions
        {
            ElectionGroup = "auto-start",
            HeartbeatInterval = Interval,
            HeartbeatTimeout = Interval * 5,
            ElectionInterval = Interval,
            AutoStart = autoStart
        };

        return new LeaderElectionService(
            provider,
            Options.Create(options),
            NullLogger<LeaderElectionService>.Instance);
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
