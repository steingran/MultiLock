using MultiLock.ConformanceTests.Infrastructure;
using Shouldly;
using Xunit;

namespace MultiLock.ConformanceTests.Rules;

/// <summary>
/// The rules that every <see cref="ISemaphoreProvider"/> must obey against its real backend.
/// </summary>
/// <remarks>
/// <para>
/// A provider joins the suite with a sealed class that derives from this class (or from
/// <see cref="FencingTokenSemaphoreConformanceTests"/> if it gives fencing tokens) and tells how
/// to create a provider (<see cref="CreateProvider"/>) and how fast its slots expire
/// (<see cref="Timing"/>). Each provider instance stands for one process.
/// </para>
/// <para>
/// Each rule has an ID (the <c>Rule</c> trait) that the README of this project describes.
/// </para>
/// </remarks>
[Trait("Category", "Conformance")]
public abstract class SemaphoreConformanceTests : ConformanceTestBase, IAsyncLifetime
{
    /// <summary>Metadata for calls that do not care about it.</summary>
    protected static readonly IReadOnlyDictionary<string, string> NoMetadata = new Dictionary<string, string>();

    private readonly List<ISemaphoreProvider> providers = [];

    /// <summary>
    /// Creates a provider instance that shares its backend with all other instances that this
    /// test class creates, as a provider in another process would.
    /// </summary>
    /// <returns>A new provider instance.</returns>
    protected abstract ISemaphoreProvider CreateProvider();

    /// <summary>
    /// Gets how fast the slots of the provider expire.
    /// </summary>
    protected abstract LeaseTiming Timing { get; }

    /// <summary>
    /// Stops a provider instance without releasing its slots, as if its process crashed.
    /// The default disposes the instance.
    /// </summary>
    /// <param name="provider">The instance to stop.</param>
    /// <returns>A task that completes when the instance has stopped.</returns>
    protected virtual Task AbandonAsync(ISemaphoreProvider provider)
    {
        provider.Dispose();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public virtual Task InitializeAsync() => Task.CompletedTask;

    /// <inheritdoc />
    public virtual Task DisposeAsync()
    {
        foreach (ISemaphoreProvider provider in providers)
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

    /// <summary>
    /// Creates a provider instance that is disposed at the end of the test.
    /// </summary>
    /// <returns>A new provider instance.</returns>
    protected ISemaphoreProvider NewProvider()
    {
        ISemaphoreProvider provider = CreateProvider();
        lock (providers)
        {
            providers.Add(provider);
        }

        return provider;
    }

    /// <summary>
    /// Acquires a slot with the given timeout, or with the timeout of <see cref="Timing"/>.
    /// </summary>
    protected Task<bool> AcquireAsync(ISemaphoreProvider provider, string semaphore, string holder, int maxCount,
        IReadOnlyDictionary<string, string>? metadata = null, TimeSpan? timeout = null) =>
        provider.TryAcquireAsync(semaphore, holder, maxCount, metadata ?? NoMetadata, timeout ?? Timing.Timeout);

    [SkippableFact]
    [Rule("SEM-01")]
    public Task HealthCheck_WhenBackendIsReachable_ReturnsTrue() => RunRuleAsync(async () =>
    {
        ISemaphoreProvider provider = NewProvider();

        (await provider.HealthCheckAsync()).ShouldBeTrue();
    });

    [SkippableFact]
    [Rule("SEM-02")]
    public Task EmptySemaphore_HasNoHolders() => RunRuleAsync(async () =>
    {
        ISemaphoreProvider provider = NewProvider();
        string semaphore = Names.Unique("empty");

        (await provider.GetCurrentCountAsync(semaphore, Timing.Timeout)).ShouldBe(0);
        (await provider.GetHoldersAsync(semaphore)).ShouldBeEmpty();
        (await provider.IsHoldingAsync(semaphore, "anyone")).ShouldBeFalse();
    });

    [SkippableFact]
    [Rule("SEM-03")]
    public Task Acquire_UpToMaxCount_SucceedsAndThenRefuses() => RunRuleAsync(async () =>
    {
        const int maxCount = 3;
        ISemaphoreProvider first = NewProvider();
        ISemaphoreProvider second = NewProvider();
        string semaphore = Names.Unique("capacity");

        (await AcquireAsync(first, semaphore, "holder-1", maxCount)).ShouldBeTrue();
        (await AcquireAsync(second, semaphore, "holder-2", maxCount)).ShouldBeTrue();
        (await AcquireAsync(first, semaphore, "holder-3", maxCount)).ShouldBeTrue();

        (await AcquireAsync(second, semaphore, "holder-4", maxCount)).ShouldBeFalse("the semaphore is full");

        (await second.GetCurrentCountAsync(semaphore, Timing.Timeout)).ShouldBe(maxCount);
        (await second.IsHoldingAsync(semaphore, "holder-1")).ShouldBeTrue("another process must see the holder");
        (await first.IsHoldingAsync(semaphore, "holder-4")).ShouldBeFalse();
    });

    [SkippableFact]
    [Rule("SEM-04")]
    public Task Acquire_ByACurrentHolder_IsARenewalThatUsesNoExtraSlot() => RunRuleAsync(async () =>
    {
        const int maxCount = 2;
        ISemaphoreProvider provider = NewProvider();
        string semaphore = Names.Unique("renewal");

        (await AcquireAsync(provider, semaphore, "holder-1", maxCount)).ShouldBeTrue();
        (await AcquireAsync(provider, semaphore, "holder-1", maxCount)).ShouldBeTrue();
        (await provider.GetCurrentCountAsync(semaphore, Timing.Timeout)).ShouldBe(1);

        (await AcquireAsync(provider, semaphore, "holder-2", maxCount)).ShouldBeTrue();
        (await AcquireAsync(provider, semaphore, "holder-1", maxCount)).ShouldBeTrue("a holder can renew while the semaphore is full");
        (await provider.GetCurrentCountAsync(semaphore, Timing.Timeout)).ShouldBe(maxCount);
    });

    [SkippableFact]
    [Rule("SEM-05")]
    public Task Release_FreesTheSlotAtOnce() => RunRuleAsync(async () =>
    {
        ISemaphoreProvider holder = NewProvider();
        ISemaphoreProvider waiter = NewProvider();
        string semaphore = Names.Unique("release");

        (await AcquireAsync(holder, semaphore, "holder-1", 1)).ShouldBeTrue();
        (await AcquireAsync(waiter, semaphore, "holder-2", 1)).ShouldBeFalse();

        await holder.ReleaseAsync(semaphore, "holder-1");

        (await waiter.IsHoldingAsync(semaphore, "holder-1")).ShouldBeFalse();
        (await waiter.GetCurrentCountAsync(semaphore, Timing.Timeout)).ShouldBe(0);
        (await AcquireAsync(waiter, semaphore, "holder-2", 1)).ShouldBeTrue(
            "a released slot must be free at once, without waiting for it to expire");
    });

    [SkippableFact]
    [Rule("SEM-06")]
    public Task Release_ByANonHolder_DoesNothing() => RunRuleAsync(async () =>
    {
        ISemaphoreProvider holder = NewProvider();
        ISemaphoreProvider other = NewProvider();
        string semaphore = Names.Unique("release-other");

        (await AcquireAsync(holder, semaphore, "holder-1", 2)).ShouldBeTrue();

        await other.ReleaseAsync(semaphore, "holder-2");
        await other.ReleaseAsync(Names.Unique("release-empty"), "holder-2");

        (await other.IsHoldingAsync(semaphore, "holder-1")).ShouldBeTrue();
        (await other.GetCurrentCountAsync(semaphore, Timing.Timeout)).ShouldBe(1);
    });

    [SkippableFact]
    [Rule("SEM-07")]
    public Task Release_Twice_DoesNotThrow() => RunRuleAsync(async () =>
    {
        ISemaphoreProvider provider = NewProvider();
        string semaphore = Names.Unique("release-twice");

        (await AcquireAsync(provider, semaphore, "holder-1", 1)).ShouldBeTrue();

        await provider.ReleaseAsync(semaphore, "holder-1");
        await provider.ReleaseAsync(semaphore, "holder-1");

        (await provider.GetCurrentCountAsync(semaphore, Timing.Timeout)).ShouldBe(0);
    });

    [SkippableFact]
    [Rule("SEM-08")]
    public Task Heartbeat_ReturnsTrueOnlyForAHolder() => RunRuleAsync(async () =>
    {
        ISemaphoreProvider holder = NewProvider();
        ISemaphoreProvider other = NewProvider();
        string semaphore = Names.Unique("heartbeat");

        (await AcquireAsync(holder, semaphore, "holder-1", 2)).ShouldBeTrue();

        (await holder.UpdateHeartbeatAsync(semaphore, "holder-1", NoMetadata)).ShouldBeTrue();
        (await other.UpdateHeartbeatAsync(semaphore, "holder-2", NoMetadata)).ShouldBeFalse();
        (await other.UpdateHeartbeatAsync(Names.Unique("heartbeat-empty"), "holder-2", NoMetadata)).ShouldBeFalse();
        (await other.GetCurrentCountAsync(semaphore, Timing.Timeout)).ShouldBe(1, "a failed heartbeat must not take a slot");

        await holder.ReleaseAsync(semaphore, "holder-1");
        (await holder.UpdateHeartbeatAsync(semaphore, "holder-1", NoMetadata)).ShouldBeFalse("a released holder holds no slot");
    });

    [SkippableFact]
    [Rule("SEM-09")]
    public Task Holders_ReportTheirIdsMetadataAndTimes() => RunRuleAsync(async () =>
    {
        ISemaphoreProvider first = NewProvider();
        ISemaphoreProvider observer = NewProvider();
        string semaphore = Names.Unique("holders");
        var metadataOne = new Dictionary<string, string> { ["host"] = "node-1", ["note"] = "æøå \"quoted\"" };
        var metadataTwo = new Dictionary<string, string> { ["host"] = "node-2" };

        (await AcquireAsync(first, semaphore, "holder-1", 3, metadataOne)).ShouldBeTrue();
        (await AcquireAsync(first, semaphore, "holder-2", 3, metadataTwo)).ShouldBeTrue();

        IReadOnlyList<SemaphoreHolder> holders = await observer.GetHoldersAsync(semaphore);

        holders.Select(h => h.HolderId).ShouldBe(["holder-1", "holder-2"], ignoreOrder: true);
        holders.Single(h => h.HolderId == "holder-1").Metadata.ShouldBe(metadataOne, ignoreOrder: true);
        holders.Single(h => h.HolderId == "holder-2").Metadata.ShouldBe(metadataTwo, ignoreOrder: true);
        foreach (SemaphoreHolder holder in holders)
        {
            // A store may keep the two times with different precision (Redis keeps milliseconds in a score).
            (holder.LastHeartbeat - holder.AcquiredAt).ShouldBeGreaterThan(-TimeSpan.FromMilliseconds(1),
                "the last heartbeat cannot come before the acquisition");
        }
    });

    [SkippableFact]
    [Rule("SEM-10")]
    public Task Heartbeat_ReplacesMetadataAndKeepsAcquiredAt() => RunRuleAsync(async () =>
    {
        ISemaphoreProvider holder = NewProvider();
        ISemaphoreProvider observer = NewProvider();
        string semaphore = Names.Unique("heartbeat-metadata");
        var initial = new Dictionary<string, string> { ["state"] = "starting" };
        var updated = new Dictionary<string, string> { ["state"] = "running", ["load"] = "0.5" };

        (await AcquireAsync(holder, semaphore, "holder-1", 1, initial)).ShouldBeTrue();
        SemaphoreHolder before = (await observer.GetHoldersAsync(semaphore)).ShouldHaveSingleItem();
        await Task.Delay(TimeSpan.FromMilliseconds(1100));

        (await holder.UpdateHeartbeatAsync(semaphore, "holder-1", updated)).ShouldBeTrue();

        SemaphoreHolder after = (await observer.GetHoldersAsync(semaphore)).ShouldHaveSingleItem();
        after.Metadata.ShouldBe(updated, ignoreOrder: true);
        after.LastHeartbeat.ShouldBeGreaterThan(before.LastHeartbeat);
        after.AcquiredAt.ShouldBe(before.AcquiredAt, TimeSpan.FromMilliseconds(1), "a heartbeat does not acquire a new slot");
    });

    [SkippableFact]
    [Rule("SEM-11")]
    public Task Semaphores_AreIndependent() => RunRuleAsync(async () =>
    {
        ISemaphoreProvider provider = NewProvider();
        string semaphoreA = Names.Unique("sem-a");
        string semaphoreB = Names.Unique("sem-b");

        (await AcquireAsync(provider, semaphoreA, "holder-1", 1)).ShouldBeTrue();
        (await AcquireAsync(provider, semaphoreB, "holder-2", 1)).ShouldBeTrue("a full semaphore must not affect another");

        (await provider.IsHoldingAsync(semaphoreB, "holder-1")).ShouldBeFalse();
        (await provider.GetCurrentCountAsync(semaphoreA, Timing.Timeout)).ShouldBe(1);
        (await provider.GetCurrentCountAsync(semaphoreB, Timing.Timeout)).ShouldBe(1);
    });

    [SkippableFact]
    [Rule("SEM-12")]
    public Task ConcurrentAcquire_FromManyInstances_GrantsBetweenOneAndMaxCountSlots() => RunRuleAsync(async () =>
    {
        const int contenders = 12;
        const int maxCount = 3;
        string semaphore = Names.Unique("race");
        ISemaphoreProvider[] instances = Enumerable.Range(0, contenders).Select(_ => NewProvider()).ToArray();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<bool>[] attempts = instances.Select((provider, i) => Task.Run(async () =>
        {
            await start.Task;
            return await AcquireAsync(provider, semaphore, $"holder-{i}", maxCount, timeout: LeaseTiming.RaceTimeout);
        })).ToArray();
        start.SetResult();
        bool[] results = await Task.WhenAll(attempts);

        // Safety: never more than maxCount. Progress: a burst of contenders for a free semaphore
        // must not all lose. A provider may grant fewer than maxCount in one burst.
        int granted = results.Count(acquired => acquired);
        granted.ShouldBeInRange(1, maxCount, "at least one contender must win, and no more than maxCount");
        (await instances[0].GetCurrentCountAsync(semaphore, LeaseTiming.RaceTimeout)).ShouldBe(granted);
        (await instances[0].GetHoldersAsync(semaphore)).Count.ShouldBe(granted);
    });

    [SkippableFact]
    [Rule("SEM-13")]
    public Task ContendedSemaphore_NeverHasMoreThanMaxCountHolders() => RunRuleAsync(async () =>
    {
        const int contenders = 6;
        const int maxCount = 2;
        TimeSpan duration = TimeSpan.FromSeconds(5);
        string semaphore = Names.Unique("mutex");
        int inside = 0;
        int maxInside = 0;
        int acquisitions = 0;
        using var stop = new CancellationTokenSource(duration);

        await Task.WhenAll(Enumerable.Range(0, contenders).Select(i => Task.Run(async () =>
        {
            ISemaphoreProvider provider = NewProvider();
            string holder = $"holder-{i}";
            while (!stop.IsCancellationRequested)
            {
                if (!await AcquireAsync(provider, semaphore, holder, maxCount))
                {
                    await Task.Delay(Random.Shared.Next(1, 20));
                    continue;
                }

                int now = Interlocked.Increment(ref inside);
                InterlockedMax(ref maxInside, now);
                Interlocked.Increment(ref acquisitions);
                await Task.Delay(Random.Shared.Next(1, 20));
                Interlocked.Decrement(ref inside);
                await provider.ReleaseAsync(semaphore, holder);
            }
        })));

        maxInside.ShouldBeLessThanOrEqualTo(maxCount, "more holders than maxCount held a slot at the same time");
        acquisitions.ShouldBeGreaterThan(contenders, "slots must pass between the contenders");
    });

    [SkippableFact]
    [Rule("SEM-14")]
    public Task AbandonedSlot_ExpiresAndCanBeTakenOver() => RunRuleAsync(async () =>
    {
        ISemaphoreProvider holder = NewProvider();
        ISemaphoreProvider waiter = NewProvider();
        string semaphore = Names.Unique("abandoned");

        (await AcquireAsync(holder, semaphore, "holder-1", 1)).ShouldBeTrue();
        (await AcquireAsync(waiter, semaphore, "holder-2", 1)).ShouldBeFalse();

        await AbandonAsync(holder);

        bool tookOver = await Eventually.BecomesTrueAsync(
            () => AcquireAsync(waiter, semaphore, "holder-2", 1),
            Timing.ExpiryWindow + LeaseTiming.Grace);
        tookOver.ShouldBeTrue($"the slot must expire within {Timing.ExpiryWindow} after the holder stops");
        (await waiter.IsHoldingAsync(semaphore, "holder-1")).ShouldBeFalse();
        (await waiter.GetCurrentCountAsync(semaphore, Timing.Timeout)).ShouldBe(1);
        (await waiter.GetHoldersAsync(semaphore)).ShouldHaveSingleItem().HolderId.ShouldBe("holder-2");
    });

    [SkippableFact]
    [Rule("SEM-15")]
    public Task Holder_ThatSendsHeartbeats_KeepsItsSlotPastTheExpiryWindow() => RunRuleAsync(async () =>
    {
        ISemaphoreProvider holder = NewProvider();
        ISemaphoreProvider waiter = NewProvider();
        string semaphore = Names.Unique("kept");
        TimeSpan interval = Timing.ExpiryWindow / 4;
        DateTimeOffset end = DateTimeOffset.UtcNow + Timing.ExpiryWindow * 1.5;

        (await AcquireAsync(holder, semaphore, "holder-1", 1)).ShouldBeTrue();

        while (DateTimeOffset.UtcNow < end)
        {
            await Task.Delay(interval);
            (await holder.UpdateHeartbeatAsync(semaphore, "holder-1", NoMetadata)).ShouldBeTrue("the holder must keep its slot");
            (await AcquireAsync(waiter, semaphore, "holder-2", 1)).ShouldBeFalse("the slot of a live holder must not expire");
        }
    });

    [SkippableFact]
    [Rule("SEM-16")]
    public Task Operations_WithACanceledToken_ThrowOperationCanceledException() => RunRuleAsync(async () =>
    {
        ISemaphoreProvider provider = NewProvider();
        string semaphore = Names.Unique("canceled");
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() =>
            provider.TryAcquireAsync(semaphore, "holder-1", 1, NoMetadata, Timing.Timeout, canceled.Token));
        await Should.ThrowAsync<OperationCanceledException>(() =>
            provider.GetHoldersAsync(semaphore, canceled.Token));

        (await provider.GetCurrentCountAsync(semaphore, Timing.Timeout)).ShouldBe(0, "a canceled acquire must not take a slot");
    });

    [SkippableFact]
    [Rule("SEM-17")]
    public Task Dispose_Twice_DoesNotThrow() => RunRuleAsync(() =>
    {
        ISemaphoreProvider provider = CreateProvider();

        provider.Dispose();
        Should.NotThrow(provider.Dispose);
        return Task.CompletedTask;
    });

    /// <summary>
    /// Sets <paramref name="target"/> to <paramref name="value"/> if the value is larger.
    /// </summary>
    protected static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value &&
               Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }
}
