using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

/// <summary>
/// Tests for <see cref="LeaderInfo"/>.
/// </summary>
public class LeaderInfoTests
{
    private static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public void IsHealthy_WithClock_AtTheTimeout_ShouldReturnTrue()
    {
        var clock = new FakeTimeProvider();
        var leader = new LeaderInfo("leader-1", clock.GetUtcNow(), clock.GetUtcNow());

        clock.Advance(HeartbeatTimeout);

        leader.IsHealthy(HeartbeatTimeout, clock).ShouldBeTrue();
    }

    [Fact]
    public void IsHealthy_WithClock_AfterTheTimeout_ShouldReturnFalse()
    {
        var clock = new FakeTimeProvider();
        var leader = new LeaderInfo("leader-1", clock.GetUtcNow(), clock.GetUtcNow());

        clock.Advance(HeartbeatTimeout + TimeSpan.FromTicks(1));

        leader.IsHealthy(HeartbeatTimeout, clock).ShouldBeFalse();
    }

    [Fact]
    public void IsHealthy_WithNullClock_ShouldThrowArgumentNullException()
    {
        var leader = new LeaderInfo("leader-1", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

        Should.Throw<ArgumentNullException>(() => leader.IsHealthy(HeartbeatTimeout, null!))
            .ParamName.ShouldBe("timeProvider");
    }

    [Fact]
    public void IsHealthy_WithoutClock_ShouldUseTheSystemClock()
    {
        DateTimeOffset now = TimeProvider.System.GetUtcNow();
        var recent = new LeaderInfo("leader-1", now.AddMinutes(-1), now.AddSeconds(-5));
        var stale = new LeaderInfo("leader-2", now.AddMinutes(-5), now.AddSeconds(-60));

        recent.IsHealthy(HeartbeatTimeout).ShouldBeTrue();
        stale.IsHealthy(HeartbeatTimeout).ShouldBeFalse();
    }
}
