using MultiLock.ConformanceTests.Infrastructure;
using Shouldly;
using Xunit;

namespace MultiLock.ConformanceTests.Rules;

/// <summary>
/// The rules that every <see cref="IFencingTokenSemaphoreProvider"/> must obey against its real
/// backend, on top of the rules of <see cref="SemaphoreConformanceTests"/>.
/// </summary>
/// <remarks>
/// These rules check the contract that <see cref="IFencingTokenSemaphoreProvider"/> describes. A
/// provider that implements only <see cref="ISemaphoreProvider"/> derives from
/// <see cref="SemaphoreConformanceTests"/> instead.
/// </remarks>
public abstract class FencingTokenSemaphoreConformanceTests : SemaphoreConformanceTests
{
    /// <summary>
    /// Creates a provider instance that shares its backend with all other instances that this
    /// test class creates.
    /// </summary>
    /// <returns>A new provider instance.</returns>
    protected abstract override IFencingTokenSemaphoreProvider CreateProvider();

    /// <summary>
    /// Gets a value that tells whether <see cref="ISemaphoreProvider.GetHoldersAsync"/> reports the
    /// fencing token of each holder. <see cref="SemaphoreHolder.FencingToken"/> allows a provider
    /// to report <see langword="null"/>.
    /// </summary>
    protected virtual bool HoldersReportFencingTokens => true;

    private IFencingTokenSemaphoreProvider NewFencingProvider() => (IFencingTokenSemaphoreProvider)NewProvider();

    private Task<SemaphoreAcquireResult> AcquireWithTokenAsync(IFencingTokenSemaphoreProvider provider,
        string semaphore, string holder, int maxCount) =>
        provider.TryAcquireWithFencingTokenAsync(semaphore, holder, maxCount, NoMetadata, Timing.Timeout);

    [SkippableFact]
    [Rule("FT-01")]
    public Task Tokens_IncreaseWithEachAcquisition_AcrossInstancesAndAfterTheSemaphoreEmpties() => RunRuleAsync(async () =>
    {
        IFencingTokenSemaphoreProvider first = NewFencingProvider();
        IFencingTokenSemaphoreProvider second = NewFencingProvider();
        string semaphore = Names.Unique("increasing");
        long previous = long.MinValue;

        for (int i = 0; i < 6; i++)
        {
            IFencingTokenSemaphoreProvider provider = i % 2 == 0 ? first : second;
            string holder = $"holder-{i % 2}";

            SemaphoreAcquireResult result = await AcquireWithTokenAsync(provider, semaphore, holder, 1);

            result.Acquired.ShouldBeTrue($"acquisition {i} should succeed");
            long token = result.FencingToken.ShouldNotBeNull($"acquisition {i} must have a token");
            token.ShouldBeGreaterThan(previous, $"the token of acquisition {i} must be larger than every earlier token");
            previous = token;

            // Releasing empties the semaphore; the counter must survive that.
            await provider.ReleaseAsync(semaphore, holder);
        }
    });

    [SkippableFact]
    [Rule("FT-02")]
    public Task Renewal_Heartbeat_AndPlainAcquire_KeepTheToken() => RunRuleAsync(async () =>
    {
        IFencingTokenSemaphoreProvider provider = NewFencingProvider();
        string semaphore = Names.Unique("renewal");

        SemaphoreAcquireResult acquired = await AcquireWithTokenAsync(provider, semaphore, "holder-1", 1);
        long token = acquired.FencingToken.ShouldNotBeNull();

        (await AcquireWithTokenAsync(provider, semaphore, "holder-1", 1)).ShouldBe(SemaphoreAcquireResult.Success(token));
        (await provider.UpdateHeartbeatAsync(semaphore, "holder-1", NoMetadata)).ShouldBeTrue();
        (await AcquireWithTokenAsync(provider, semaphore, "holder-1", 1)).ShouldBe(SemaphoreAcquireResult.Success(token));
        (await provider.TryAcquireAsync(semaphore, "holder-1", 1, NoMetadata, Timing.Timeout)).ShouldBeTrue();
        (await AcquireWithTokenAsync(provider, semaphore, "holder-1", 1)).ShouldBe(SemaphoreAcquireResult.Success(token));
    });

    [SkippableFact]
    [Rule("FT-03")]
    public Task RefusedAcquisition_HasNoToken_AndDoesNotUseOne() => RunRuleAsync(async () =>
    {
        IFencingTokenSemaphoreProvider holder = NewFencingProvider();
        IFencingTokenSemaphoreProvider waiter = NewFencingProvider();
        string semaphore = Names.Unique("refused");

        long first = (await AcquireWithTokenAsync(holder, semaphore, "holder-1", 1)).FencingToken.ShouldNotBeNull();

        (await AcquireWithTokenAsync(waiter, semaphore, "holder-2", 1)).ShouldBe(SemaphoreAcquireResult.NotAcquired);

        await holder.ReleaseAsync(semaphore, "holder-1");
        long second = (await AcquireWithTokenAsync(waiter, semaphore, "holder-2", 1)).FencingToken.ShouldNotBeNull();
        second.ShouldBeGreaterThan(first);
    });

    [SkippableFact]
    [Rule("FT-04")]
    public Task ConcurrentAcquisitions_GetDistinctTokens() => RunRuleAsync(async () =>
    {
        const int contenders = 8;
        string semaphore = Names.Unique("distinct");
        IFencingTokenSemaphoreProvider[] instances = Enumerable.Range(0, contenders).Select(_ => NewFencingProvider()).ToArray();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<SemaphoreAcquireResult>[] attempts = instances.Select((provider, i) => Task.Run(async () =>
        {
            await start.Task;
            return await AcquireWithTokenAsync(provider, semaphore, $"holder-{i}", contenders);
        })).ToArray();
        start.SetResult();
        SemaphoreAcquireResult[] results = await Task.WhenAll(attempts);

        results.ShouldAllBe(r => r.Acquired && r.FencingToken.HasValue);
        results.Select(r => r.FencingToken).Distinct().Count().ShouldBe(contenders, "two slots must never share a token");
    });

    [SkippableFact]
    [Rule("FT-05")]
    public Task Takeover_AfterExpiry_GetsALargerToken() => RunRuleAsync(async () =>
    {
        IFencingTokenSemaphoreProvider holder = NewFencingProvider();
        IFencingTokenSemaphoreProvider waiter = NewFencingProvider();
        string semaphore = Names.Unique("takeover");

        long abandonedToken = (await AcquireWithTokenAsync(holder, semaphore, "holder-1", 1)).FencingToken.ShouldNotBeNull();
        await AbandonAsync(holder);

        SemaphoreAcquireResult takeover = SemaphoreAcquireResult.NotAcquired;
        bool tookOver = await Eventually.BecomesTrueAsync(async () =>
        {
            takeover = await AcquireWithTokenAsync(waiter, semaphore, "holder-2", 1);
            return takeover.Acquired;
        }, Timing.ExpiryWindow + LeaseTiming.Grace);

        tookOver.ShouldBeTrue();
        takeover.FencingToken.ShouldNotBeNull().ShouldBeGreaterThan(abandonedToken,
            "the resource must be able to refuse the late writes of the holder whose slot expired");
    });

    [SkippableFact]
    [Rule("FT-06")]
    public Task SlotAcquiredWithoutAToken_GetsOneOnRenewal() => RunRuleAsync(async () =>
    {
        IFencingTokenSemaphoreProvider provider = NewFencingProvider();
        string semaphore = Names.Unique("plain-first");

        (await provider.TryAcquireAsync(semaphore, "holder-1", 1, NoMetadata, Timing.Timeout)).ShouldBeTrue();

        SemaphoreAcquireResult renewed = await AcquireWithTokenAsync(provider, semaphore, "holder-1", 1);
        renewed.Acquired.ShouldBeTrue();
        long token = renewed.FencingToken.ShouldNotBeNull("a slot acquired through ISemaphoreProvider also has a token");
        (await AcquireWithTokenAsync(provider, semaphore, "holder-1", 1)).ShouldBe(SemaphoreAcquireResult.Success(token));
    });

    [SkippableFact]
    [Rule("FT-07")]
    public Task Holders_ReportTheTokenOfTheirSlot() => RunRuleAsync(async () =>
    {
        IFencingTokenSemaphoreProvider provider = NewFencingProvider();
        IFencingTokenSemaphoreProvider observer = NewFencingProvider();
        string semaphore = Names.Unique("holder-token");

        long token = (await AcquireWithTokenAsync(provider, semaphore, "holder-1", 2)).FencingToken.ShouldNotBeNull();

        SemaphoreHolder holder = (await observer.GetHoldersAsync(semaphore)).ShouldHaveSingleItem();
        if (HoldersReportFencingTokens)
            holder.FencingToken.ShouldBe(token);
        else
            holder.FencingToken.ShouldBeNull("a provider that cannot report tokens must report null, never a wrong token");
    });
}
