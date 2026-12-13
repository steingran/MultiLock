using MultiLock.Extensions;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

/// <summary>
/// Deterministic tests for <see cref="LeadershipAsyncEnumerableExtensions.DistinctUntilChanged"/>.
/// They feed a synthetic event stream, so they do not depend on the leader election service or on timing.
/// </summary>
public class DistinctUntilChangedTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task DistinctUntilChanged_ShouldDropConsecutiveEqualStatuses_WhenTheyAreSeparateObjects()
    {
        // Arrange - each status is a new object, as LeaderElectionService creates for every change.
        // Only the timestamps differ between the duplicates.
        LeadershipChangedEventArgs first = Event(LeadershipStatus.Follower(Leader("node-a", T0)));
        LeadershipChangedEventArgs duplicate1 = Event(LeadershipStatus.Follower(Leader("node-a", T0.AddSeconds(5))));
        LeadershipChangedEventArgs duplicate2 = Event(new LeadershipStatus(
            false,
            Leader("node-a", T0.AddSeconds(10)),
            lastElectionAttempt: T0.AddSeconds(10),
            nextElectionAttempt: T0.AddSeconds(15)));

        // Act
        List<LeadershipChangedEventArgs> result = await RunAsync(first, duplicate1, duplicate2);

        // Assert - the first event of the run is the one that is kept
        result.Count.ShouldBe(1);
        result[0].ShouldBeSameAs(first);
    }

    [Fact]
    public async Task DistinctUntilChanged_ShouldEmit_WhenLeaderIdChanges()
    {
        LeadershipChangedEventArgs followerOfA = Event(LeadershipStatus.Follower(Leader("node-a", T0)));
        LeadershipChangedEventArgs followerOfB = Event(LeadershipStatus.Follower(Leader("node-b", T0)));

        List<LeadershipChangedEventArgs> result = await RunAsync(followerOfA, followerOfB);

        result.Count.ShouldBe(2);
        result[0].ShouldBeSameAs(followerOfA);
        result[1].ShouldBeSameAs(followerOfB);
    }

    [Fact]
    public async Task DistinctUntilChanged_ShouldEmit_WhenIsLeaderChanges()
    {
        // Same leader id, but this instance's own IsLeader flag differs
        LeadershipChangedEventArgs leader = Event(LeadershipStatus.Leader(Leader("node-a", T0)));
        LeadershipChangedEventArgs follower = Event(LeadershipStatus.Follower(Leader("node-a", T0)));

        List<LeadershipChangedEventArgs> result = await RunAsync(leader, follower);

        result.Count.ShouldBe(2);
        result[0].ShouldBeSameAs(leader);
        result[1].ShouldBeSameAs(follower);
    }

    [Fact]
    public async Task DistinctUntilChanged_ShouldTreatNoLeaderAndFollowerWithUnknownLeaderAsEqual()
    {
        LeadershipChangedEventArgs noLeader = Event(LeadershipStatus.NoLeader(T0, T0.AddSeconds(5)));
        LeadershipChangedEventArgs unknownLeader = Event(LeadershipStatus.Follower());

        List<LeadershipChangedEventArgs> result = await RunAsync(noLeader, unknownLeader);

        result.Count.ShouldBe(1);
        result[0].ShouldBeSameAs(noLeader);
    }

    [Fact]
    public async Task DistinctUntilChanged_ShouldEmit_WhenLeaderBecomesKnownOrUnknown()
    {
        LeadershipChangedEventArgs unknown1 = Event(LeadershipStatus.Follower());
        LeadershipChangedEventArgs known = Event(LeadershipStatus.Follower(Leader("node-a", T0)));
        LeadershipChangedEventArgs unknown2 = Event(LeadershipStatus.Follower());

        List<LeadershipChangedEventArgs> result = await RunAsync(unknown1, known, unknown2);

        result.Count.ShouldBe(3);
        result[0].ShouldBeSameAs(unknown1);
        result[1].ShouldBeSameAs(known);
        result[2].ShouldBeSameAs(unknown2);
    }

    [Fact]
    public async Task DistinctUntilChanged_ShouldOnlyDropConsecutiveDuplicates()
    {
        // A, A, B, B, A: the second A run is not consecutive with the first, so it is emitted
        LeadershipChangedEventArgs a1 = Event(LeadershipStatus.Follower(Leader("node-a", T0)));
        LeadershipChangedEventArgs a2 = Event(LeadershipStatus.Follower(Leader("node-a", T0.AddSeconds(1))));
        LeadershipChangedEventArgs b1 = Event(LeadershipStatus.Follower(Leader("node-b", T0.AddSeconds(2))));
        LeadershipChangedEventArgs b2 = Event(LeadershipStatus.Follower(Leader("node-b", T0.AddSeconds(3))));
        LeadershipChangedEventArgs a3 = Event(LeadershipStatus.Follower(Leader("node-a", T0.AddSeconds(4))));

        List<LeadershipChangedEventArgs> result = await RunAsync(a1, a2, b1, b2, a3);

        result.Count.ShouldBe(3);
        result[0].ShouldBeSameAs(a1);
        result[1].ShouldBeSameAs(b1);
        result[2].ShouldBeSameAs(a3);
    }

    [Fact]
    public async Task DistinctUntilChanged_ShouldCompareLeaderIdsOrdinally()
    {
        LeadershipChangedEventArgs lower = Event(LeadershipStatus.Follower(Leader("node-a", T0)));
        LeadershipChangedEventArgs upper = Event(LeadershipStatus.Follower(Leader("NODE-A", T0)));

        List<LeadershipChangedEventArgs> result = await RunAsync(lower, upper);

        result.Count.ShouldBe(2);
    }

    [Fact]
    public async Task DistinctUntilChanged_ShouldYieldNothing_WhenSourceIsEmpty()
    {
        List<LeadershipChangedEventArgs> result = await RunAsync();

        result.ShouldBeEmpty();
    }

    private static LeaderInfo Leader(string leaderId, DateTimeOffset time) =>
        new(leaderId, time, time);

    private static LeadershipChangedEventArgs Event(LeadershipStatus currentStatus) =>
        new(LeadershipStatus.NoLeader(), currentStatus);

    private static async Task<List<LeadershipChangedEventArgs>> RunAsync(params LeadershipChangedEventArgs[] events)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = new List<LeadershipChangedEventArgs>();

        await foreach (LeadershipChangedEventArgs e in Source(events).DistinctUntilChanged(cts.Token))
        {
            result.Add(e);
        }

        return result;
    }

    private static async IAsyncEnumerable<LeadershipChangedEventArgs> Source(IEnumerable<LeadershipChangedEventArgs> events)
    {
        foreach (LeadershipChangedEventArgs e in events)
        {
            await Task.Yield();
            yield return e;
        }
    }
}
