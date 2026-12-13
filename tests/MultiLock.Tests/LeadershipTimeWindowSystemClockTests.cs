using MultiLock.Extensions;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

/// <summary>
/// Tests that the time-window operators without a <see cref="TimeProvider"/> work, measured with the system clock.
/// <see cref="LeadershipExtensionMethodsTests"/> tests their behaviour in detail on a fake clock.
/// </summary>
public class LeadershipTimeWindowSystemClockTests
{
    [Fact]
    public async Task Buffer_WithoutClock_GivesTheEventsOfAnOpenWindowWhenTheSourceEnds()
    {
        LeadershipChangedEventArgs[] events = CreateEvents(2);

        var buffers = new List<IReadOnlyList<LeadershipChangedEventArgs>>();
        await foreach (IReadOnlyList<LeadershipChangedEventArgs> buffer in Events(events).Buffer(TimeSpan.FromHours(1)))
            buffers.Add(buffer.ToArray());

        buffers.ShouldHaveSingleItem().ShouldBe(events);
    }

    [Fact]
    public async Task Throttle_WithoutClock_DropsEventsWithinTheWindow()
    {
        LeadershipChangedEventArgs[] events = CreateEvents(2);

        var passed = new List<LeadershipChangedEventArgs>();
        await foreach (LeadershipChangedEventArgs e in Events(events).Throttle(TimeSpan.FromHours(1)))
            passed.Add(e);

        passed.ShouldHaveSingleItem().ShouldBeSameAs(events[0]);
    }

    [Fact]
    public async Task Debounce_WithoutClock_GivesTheEvent()
    {
        LeadershipChangedEventArgs[] events = CreateEvents(1);

        var passed = new List<LeadershipChangedEventArgs>();
        await foreach (LeadershipChangedEventArgs e in Events(events).Debounce(TimeSpan.FromMilliseconds(1)))
            passed.Add(e);

        passed.ShouldHaveSingleItem().ShouldBeSameAs(events[0]);
    }

    private static LeadershipChangedEventArgs[] CreateEvents(int count) =>
        Enumerable.Range(0, count)
            .Select(_ => new LeadershipChangedEventArgs(LeadershipStatus.NoLeader(), LeadershipStatus.Follower()))
            .ToArray();

    private static async IAsyncEnumerable<LeadershipChangedEventArgs> Events(IEnumerable<LeadershipChangedEventArgs> events)
    {
        await Task.CompletedTask;
        foreach (LeadershipChangedEventArgs e in events)
            yield return e;
    }
}
