using MultiLock.ConformanceTests.Infrastructure;
using Shouldly;
using Xunit;

namespace MultiLock.ConformanceTests.Rules;

/// <summary>
/// The rules that every <see cref="ILeaderElectionProvider"/> must obey against its real backend.
/// </summary>
/// <remarks>
/// <para>
/// A provider joins the suite with a sealed class that derives from this class and tells how to
/// create a provider (<see cref="CreateProvider"/>) and how fast its leases expire
/// (<see cref="Timing"/>). Each provider instance stands for one process: the rules create
/// several instances to check what one process sees of the leadership of another.
/// </para>
/// <para>
/// Each rule has an ID (the <c>Rule</c> trait) that the README of this project describes.
/// </para>
/// </remarks>
[Trait("Category", "Conformance")]
public abstract class LeaderElectionConformanceTests : ConformanceTestBase, IAsyncLifetime
{
    private static readonly IReadOnlyDictionary<string, string> noMetadata = new Dictionary<string, string>();
    private readonly List<ILeaderElectionProvider> providers = [];

    /// <summary>
    /// Creates a provider instance that shares its backend with all other instances that this
    /// test class creates, as a provider in another process would.
    /// </summary>
    /// <returns>A new provider instance.</returns>
    protected abstract ILeaderElectionProvider CreateProvider();

    /// <summary>
    /// Gets how fast the leases of the provider expire.
    /// </summary>
    protected abstract LeaseTiming Timing { get; }

    /// <summary>
    /// Stops a provider instance without releasing its leadership, as if its process crashed.
    /// The default disposes the instance.
    /// </summary>
    /// <param name="provider">The instance to stop.</param>
    /// <returns>A task that completes when the instance has stopped.</returns>
    protected virtual Task AbandonAsync(ILeaderElectionProvider provider)
    {
        provider.Dispose();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public virtual Task InitializeAsync() => Task.CompletedTask;

    /// <inheritdoc />
    public virtual Task DisposeAsync()
    {
        foreach (ILeaderElectionProvider provider in providers)
        {
            try
            {
                provider.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // A rule disposed it already.
            }
        }

        return Task.CompletedTask;
    }

    private ILeaderElectionProvider NewProvider()
    {
        ILeaderElectionProvider provider = CreateProvider();
        providers.Add(provider);
        return provider;
    }

    private Task<bool> AcquireAsync(ILeaderElectionProvider provider, string group, string participant,
        IReadOnlyDictionary<string, string>? metadata = null, TimeSpan? timeout = null) =>
        provider.TryAcquireLeadershipAsync(group, participant, metadata ?? noMetadata, timeout ?? Timing.Timeout);

    [SkippableFact]
    [Rule("LE-01")]
    public Task HealthCheck_WhenBackendIsReachable_ReturnsTrue() => RunRuleAsync(async () =>
    {
        ILeaderElectionProvider provider = NewProvider();

        (await provider.HealthCheckAsync()).ShouldBeTrue();
    });

    [SkippableFact]
    [Rule("LE-02")]
    public Task EmptyGroup_HasNoLeader() => RunRuleAsync(async () =>
    {
        ILeaderElectionProvider provider = NewProvider();
        string group = Names.Unique("empty");

        (await provider.GetCurrentLeaderAsync(group)).ShouldBeNull();
        (await provider.IsLeaderAsync(group, "anyone")).ShouldBeFalse();
    });

    [SkippableFact]
    [Rule("LE-03")]
    public Task Acquire_WhenGroupHasNoLeader_MakesParticipantTheLeaderForAllInstances() => RunRuleAsync(async () =>
    {
        ILeaderElectionProvider leader = NewProvider();
        ILeaderElectionProvider observer = NewProvider();
        string group = Names.Unique("acquire");

        (await AcquireAsync(leader, group, "participant-a")).ShouldBeTrue();

        (await leader.IsLeaderAsync(group, "participant-a")).ShouldBeTrue();
        (await observer.IsLeaderAsync(group, "participant-a")).ShouldBeTrue("another process must see the leader");
        LeaderInfo? info = await observer.GetCurrentLeaderAsync(group);
        info.ShouldNotBeNull().LeaderId.ShouldBe("participant-a");
    });

    [SkippableFact]
    [Rule("LE-04")]
    public Task Acquire_WhenAnotherParticipantLeads_ReturnsFalseAndKeepsTheLeader() => RunRuleAsync(async () =>
    {
        ILeaderElectionProvider leader = NewProvider();
        ILeaderElectionProvider challenger = NewProvider();
        string group = Names.Unique("contested");

        (await AcquireAsync(leader, group, "participant-a")).ShouldBeTrue();

        (await AcquireAsync(challenger, group, "participant-b")).ShouldBeFalse();
        (await challenger.IsLeaderAsync(group, "participant-b")).ShouldBeFalse();
        (await challenger.IsLeaderAsync(group, "participant-a")).ShouldBeTrue();
        (await challenger.GetCurrentLeaderAsync(group)).ShouldNotBeNull().LeaderId.ShouldBe("participant-a");
    });

    [SkippableFact]
    [Rule("LE-05")]
    public Task Acquire_WhenParticipantAlreadyLeads_ReturnsTrue() => RunRuleAsync(async () =>
    {
        ILeaderElectionProvider leader = NewProvider();
        ILeaderElectionProvider challenger = NewProvider();
        string group = Names.Unique("reacquire");

        (await AcquireAsync(leader, group, "participant-a")).ShouldBeTrue();

        (await AcquireAsync(leader, group, "participant-a")).ShouldBeTrue(
            "acquiring again while leading is a renewal; LeaderElectionService calls it when asked to acquire while it leads");
        (await challenger.IsLeaderAsync(group, "participant-a")).ShouldBeTrue();
        (await AcquireAsync(challenger, group, "participant-b")).ShouldBeFalse();
    });

    [SkippableFact]
    [Rule("LE-06")]
    public Task Acquire_WhenParticipantAlreadyLeads_ResetsTheTimeLeadershipWasAcquired() => RunRuleAsync(async () =>
    {
        ILeaderElectionProvider leader = NewProvider();
        ILeaderElectionProvider observer = NewProvider();
        string group = Names.Unique("renewal-time");

        (await AcquireAsync(leader, group, "participant-a")).ShouldBeTrue();
        LeaderInfo first = (await observer.GetCurrentLeaderAsync(group)).ShouldNotBeNull();

        // Wait longer than one second, for stores that keep whole seconds.
        await Task.Delay(TimeSpan.FromMilliseconds(1100));
        Skip.IfNot(await AcquireAsync(leader, group, "participant-a"),
            "LE-05 fails for this provider, so there is no renewal to check.");

        LeaderInfo second = (await observer.GetCurrentLeaderAsync(group)).ShouldNotBeNull();
        second.LeaderId.ShouldBe("participant-a");
        second.LeadershipAcquiredAt.ShouldBeGreaterThan(first.LeadershipAcquiredAt,
            "acquiring again while leading sets LeadershipAcquiredAt to the time of the renewal");
    });

    [SkippableFact]
    [Rule("LE-07")]
    public Task Heartbeat_ByTheLeader_ReturnsTrueAndAdvancesLastHeartbeat() => RunRuleAsync(async () =>
    {
        ILeaderElectionProvider leader = NewProvider();
        string group = Names.Unique("heartbeat");

        (await AcquireAsync(leader, group, "participant-a")).ShouldBeTrue();
        LeaderInfo before = (await leader.GetCurrentLeaderAsync(group)).ShouldNotBeNull();
        await Task.Delay(TimeSpan.FromMilliseconds(1100));

        (await leader.UpdateHeartbeatAsync(group, "participant-a", noMetadata)).ShouldBeTrue();

        LeaderInfo after = (await leader.GetCurrentLeaderAsync(group)).ShouldNotBeNull();
        after.LeaderId.ShouldBe("participant-a");
        after.LastHeartbeat.ShouldBeGreaterThan(before.LastHeartbeat);
        after.LeadershipAcquiredAt.ShouldBe(before.LeadershipAcquiredAt,
            TimeSpan.FromMilliseconds(1), "a heartbeat does not start a new term");
    });

    [SkippableFact]
    [Rule("LE-08")]
    public Task Heartbeat_ByAParticipantThatDoesNotLead_ReturnsFalse() => RunRuleAsync(async () =>
    {
        ILeaderElectionProvider leader = NewProvider();
        ILeaderElectionProvider other = NewProvider();
        string group = Names.Unique("heartbeat-other");
        string emptyGroup = Names.Unique("heartbeat-empty");

        (await AcquireAsync(leader, group, "participant-a")).ShouldBeTrue();

        (await other.UpdateHeartbeatAsync(group, "participant-b", noMetadata)).ShouldBeFalse();
        (await other.UpdateHeartbeatAsync(emptyGroup, "participant-b", noMetadata)).ShouldBeFalse();
        (await other.IsLeaderAsync(group, "participant-a")).ShouldBeTrue("a failed heartbeat must not affect the leader");
    });

    [SkippableFact]
    [Rule("LE-09")]
    public Task Release_ByTheLeader_LetsAnotherParticipantAcquire() => RunRuleAsync(async () =>
    {
        ILeaderElectionProvider leader = NewProvider();
        ILeaderElectionProvider challenger = NewProvider();
        string group = Names.Unique("release");

        (await AcquireAsync(leader, group, "participant-a")).ShouldBeTrue();

        await leader.ReleaseLeadershipAsync(group, "participant-a");

        (await leader.IsLeaderAsync(group, "participant-a")).ShouldBeFalse();
        (await challenger.GetCurrentLeaderAsync(group)).ShouldBeNull();
        (await AcquireAsync(challenger, group, "participant-b")).ShouldBeTrue(
            "a released group must be free at once, without waiting for the lease to expire");
    });

    [SkippableFact]
    [Rule("LE-10")]
    public Task Release_ByAParticipantThatDoesNotLead_DoesNothing() => RunRuleAsync(async () =>
    {
        ILeaderElectionProvider leader = NewProvider();
        ILeaderElectionProvider other = NewProvider();
        string group = Names.Unique("release-other");

        (await AcquireAsync(leader, group, "participant-a")).ShouldBeTrue();

        await other.ReleaseLeadershipAsync(group, "participant-b");
        await other.ReleaseLeadershipAsync(Names.Unique("release-empty"), "participant-b");

        (await other.IsLeaderAsync(group, "participant-a")).ShouldBeTrue();
        (await leader.UpdateHeartbeatAsync(group, "participant-a", noMetadata)).ShouldBeTrue();
    });

    [SkippableFact]
    [Rule("LE-11")]
    public Task Release_Twice_DoesNotThrow() => RunRuleAsync(async () =>
    {
        ILeaderElectionProvider leader = NewProvider();
        string group = Names.Unique("release-twice");

        (await AcquireAsync(leader, group, "participant-a")).ShouldBeTrue();

        await leader.ReleaseLeadershipAsync(group, "participant-a");
        await leader.ReleaseLeadershipAsync(group, "participant-a");

        (await leader.GetCurrentLeaderAsync(group)).ShouldBeNull();
    });

    [SkippableFact]
    [Rule("LE-12")]
    public Task Metadata_GivenOnAcquire_IsVisibleToOtherInstances() => RunRuleAsync(async () =>
    {
        ILeaderElectionProvider leader = NewProvider();
        ILeaderElectionProvider observer = NewProvider();
        string group = Names.Unique("metadata");
        var metadata = new Dictionary<string, string>
        {
            ["host"] = "node-1",
            ["version"] = "1.2.3",
            ["with spaces"] = "and \"quotes\" and unicode: æøå"
        };

        (await AcquireAsync(leader, group, "participant-a", metadata)).ShouldBeTrue();

        LeaderInfo info = (await observer.GetCurrentLeaderAsync(group)).ShouldNotBeNull();
        info.Metadata.ShouldBe(metadata, ignoreOrder: true);
    });

    [SkippableFact]
    [Rule("LE-13")]
    public Task Metadata_GivenOnHeartbeat_ReplacesTheMetadata() => RunRuleAsync(async () =>
    {
        ILeaderElectionProvider leader = NewProvider();
        ILeaderElectionProvider observer = NewProvider();
        string group = Names.Unique("metadata-heartbeat");
        var initial = new Dictionary<string, string> { ["state"] = "starting" };
        var updated = new Dictionary<string, string> { ["state"] = "running", ["load"] = "0.5" };

        (await AcquireAsync(leader, group, "participant-a", initial)).ShouldBeTrue();
        (await leader.UpdateHeartbeatAsync(group, "participant-a", updated)).ShouldBeTrue();

        LeaderInfo info = (await observer.GetCurrentLeaderAsync(group)).ShouldNotBeNull();
        info.Metadata.ShouldBe(updated, ignoreOrder: true);
    });

    [SkippableFact]
    [Rule("LE-14")]
    public Task Groups_AreIndependent() => RunRuleAsync(async () =>
    {
        ILeaderElectionProvider first = NewProvider();
        ILeaderElectionProvider second = NewProvider();
        string groupA = Names.Unique("group-a");
        string groupB = Names.Unique("group-b");

        (await AcquireAsync(first, groupA, "participant-a")).ShouldBeTrue();
        (await AcquireAsync(second, groupB, "participant-b")).ShouldBeTrue();

        (await first.IsLeaderAsync(groupB, "participant-a")).ShouldBeFalse();
        (await second.IsLeaderAsync(groupA, "participant-b")).ShouldBeFalse();

        await first.ReleaseLeadershipAsync(groupA, "participant-a");
        (await second.IsLeaderAsync(groupB, "participant-b")).ShouldBeTrue("releasing one group must not affect another");
    });

    [SkippableFact]
    [Rule("LE-15")]
    public Task ConcurrentAcquire_FromManyInstances_ElectsExactlyOneLeader() => RunRuleAsync(async () =>
    {
        const int contenders = 10;
        const int rounds = 3;

        for (int round = 0; round < rounds; round++)
        {
            string group = Names.Unique($"race{round}");
            ILeaderElectionProvider[] instances = Enumerable.Range(0, contenders).Select(_ => NewProvider()).ToArray();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            Task<bool>[] attempts = instances.Select((provider, i) => Task.Run(async () =>
            {
                await start.Task;
                return await AcquireAsync(provider, group, $"participant-{i}", timeout: LeaseTiming.RaceTimeout);
            })).ToArray();
            start.SetResult();
            bool[] results = await Task.WhenAll(attempts);

            results.Count(acquired => acquired).ShouldBe(1, $"exactly one contender must win round {round}");
            int winner = Array.IndexOf(results, true);
            (await instances[0].GetCurrentLeaderAsync(group)).ShouldNotBeNull().LeaderId.ShouldBe($"participant-{winner}");
        }
    });

    [SkippableFact]
    [Rule("LE-16")]
    public Task ContendedElection_NeverHasTwoLeadersAtOnce() => RunRuleAsync(async () =>
    {
        const int contenders = 5;
        TimeSpan duration = TimeSpan.FromSeconds(5);
        string group = Names.Unique("mutex");
        int inside = 0;
        int maxInside = 0;
        int terms = 0;
        using var stop = new CancellationTokenSource(duration);

        await Task.WhenAll(Enumerable.Range(0, contenders).Select(i => Task.Run(async () =>
        {
            ILeaderElectionProvider provider = NewProviderLocked();
            string participant = $"participant-{i}";
            while (!stop.IsCancellationRequested)
            {
                if (!await AcquireAsync(provider, group, participant))
                {
                    await Task.Delay(Random.Shared.Next(1, 20));
                    continue;
                }

                int now = Interlocked.Increment(ref inside);
                InterlockedMax(ref maxInside, now);
                Interlocked.Increment(ref terms);
                await Task.Delay(Random.Shared.Next(1, 20));
                Interlocked.Decrement(ref inside);
                await provider.ReleaseLeadershipAsync(group, participant);
            }
        })));

        maxInside.ShouldBe(1, "two participants were leader at the same time");
        terms.ShouldBeGreaterThan(contenders, "leadership must pass between the contenders");
    });

    [SkippableFact]
    [Rule("LE-17")]
    public Task AbandonedLeadership_ExpiresAndCanBeTakenOver() => RunRuleAsync(async () =>
    {
        ILeaderElectionProvider leader = NewProvider();
        ILeaderElectionProvider challenger = NewProvider();
        string group = Names.Unique("abandoned");

        (await AcquireAsync(leader, group, "participant-a")).ShouldBeTrue();
        (await AcquireAsync(challenger, group, "participant-b")).ShouldBeFalse();

        await AbandonAsync(leader);

        bool tookOver = await Eventually.BecomesTrueAsync(
            () => AcquireAsync(challenger, group, "participant-b"),
            Timing.ExpiryWindow + LeaseTiming.Grace);
        tookOver.ShouldBeTrue($"the lease must expire within {Timing.ExpiryWindow} after the leader stops");
        (await challenger.GetCurrentLeaderAsync(group)).ShouldNotBeNull().LeaderId.ShouldBe("participant-b");
    });

    [SkippableFact]
    [Rule("LE-18")]
    public Task Leader_ThatSendsHeartbeats_KeepsLeadershipPastTheExpiryWindow() => RunRuleAsync(async () =>
    {
        ILeaderElectionProvider leader = NewProvider();
        ILeaderElectionProvider challenger = NewProvider();
        string group = Names.Unique("kept");
        TimeSpan interval = Timing.ExpiryWindow / 4;
        DateTimeOffset end = DateTimeOffset.UtcNow + Timing.ExpiryWindow * 1.5;

        (await AcquireAsync(leader, group, "participant-a")).ShouldBeTrue();

        while (DateTimeOffset.UtcNow < end)
        {
            await Task.Delay(interval);
            (await leader.UpdateHeartbeatAsync(group, "participant-a", noMetadata)).ShouldBeTrue("the leader must keep its lease");
            (await AcquireAsync(challenger, group, "participant-b")).ShouldBeFalse("the lease of a live leader must not expire");
        }
    });

    [SkippableFact]
    [Rule("LE-19")]
    public Task Operations_WithACanceledToken_ThrowOperationCanceledException() => RunRuleAsync(async () =>
    {
        ILeaderElectionProvider provider = NewProvider();
        string group = Names.Unique("canceled");
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() =>
            provider.TryAcquireLeadershipAsync(group, "participant-a", noMetadata, Timing.Timeout, canceled.Token));
        await Should.ThrowAsync<OperationCanceledException>(() =>
            provider.GetCurrentLeaderAsync(group, canceled.Token));

        (await provider.GetCurrentLeaderAsync(group)).ShouldBeNull("a canceled acquire must not take the lease");
    });

    [SkippableFact]
    [Rule("LE-20")]
    public Task Dispose_Twice_DoesNotThrow() => RunRuleAsync(() =>
    {
        ILeaderElectionProvider provider = CreateProvider();

        provider.Dispose();
        Should.NotThrow(provider.Dispose);
        return Task.CompletedTask;
    });

    private ILeaderElectionProvider NewProviderLocked()
    {
        lock (providers)
        {
            return NewProvider();
        }
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value &&
               Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }
}
