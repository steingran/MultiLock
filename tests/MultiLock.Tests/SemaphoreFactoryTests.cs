using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Moq;
using MultiLock.InMemory;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

/// <summary>
/// Tests for <see cref="SemaphoreFactory"/> and <see cref="SemaphoreLease"/>: semaphores on runtime keys.
/// </summary>
public class SemaphoreFactoryTests : IAsyncLifetime
{
    private static readonly TimeSpan waitTimeout = TimeSpan.FromSeconds(10);

    private readonly InMemorySemaphoreProvider provider = new(NullLogger<InMemorySemaphoreProvider>.Instance);
    private readonly List<SemaphoreFactory> factories = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (SemaphoreFactory factory in factories)
            await factory.DisposeAsync();
        provider.Dispose();
    }

    [Fact]
    public async Task TryAcquireAsync_FreeKey_ShouldReturnLeaseThatHoldsTheKeyInTheStore()
    {
        SemaphoreFactory factory = CreateFactory();

        await using SemaphoreLease? lease = await factory.TryAcquireAsync("order:123");

        lease.ShouldNotBeNull();
        lease.Key.ShouldBe("order:123");
        lease.SemaphoreName.ShouldBe("orders.order.3a123");
        lease.SemaphoreName.ShouldBe(factory.GetSemaphoreName("order:123"));
        lease.IsLost.ShouldBeFalse();
        lease.IsDisposed.ShouldBeFalse();
        lease.LostToken.IsCancellationRequested.ShouldBeFalse();
        (await provider.IsHoldingAsync(lease.SemaphoreName, lease.HolderId)).ShouldBeTrue();
    }

    [Fact]
    public async Task TryAcquireAsync_HeldKey_ShouldReturnNull()
    {
        SemaphoreFactory factory = CreateFactory();
        await using SemaphoreLease? first = await factory.TryAcquireAsync("order:123");

        SemaphoreLease? second = await factory.TryAcquireAsync("order:123");

        first.ShouldNotBeNull();
        second.ShouldBeNull();
    }

    [Fact]
    public async Task TryAcquireAsync_DifferentKeys_ShouldBeIndependent()
    {
        SemaphoreFactory factory = CreateFactory();

        await using SemaphoreLease? a = await factory.TryAcquireAsync("order:1");
        await using SemaphoreLease? b = await factory.TryAcquireAsync("order:2");

        a.ShouldNotBeNull();
        b.ShouldNotBeNull();
        a.HolderId.ShouldNotBe(b.HolderId);
    }

    [Fact]
    public async Task TryAcquireAsync_SameKeyInTwoFactoriesWithDifferentNames_ShouldBeIndependent()
    {
        SemaphoreFactory orders = CreateFactory(options => options.Name = "orders");
        SemaphoreFactory invoices = CreateFactory(options => options.Name = "invoices");

        await using SemaphoreLease? order = await orders.TryAcquireAsync("42");
        await using SemaphoreLease? invoice = await invoices.TryAcquireAsync("42");

        order.ShouldNotBeNull();
        invoice.ShouldNotBeNull();
    }

    [Fact]
    public async Task TryAcquireAsync_TwoProcessesOnTheSameStore_ShouldExcludeEachOther()
    {
        // Two factories with the same name on one store are two instances of the application.
        SemaphoreFactory processA = CreateFactory();
        SemaphoreFactory processB = CreateFactory();

        SemaphoreLease? leaseA = await processA.TryAcquireAsync("order:123");
        SemaphoreLease? attemptB = await processB.TryAcquireAsync("order:123");

        leaseA.ShouldNotBeNull();
        attemptB.ShouldBeNull();

        await leaseA.DisposeAsync();
        await using SemaphoreLease? leaseB = await processB.TryAcquireAsync("order:123");
        leaseB.ShouldNotBeNull();
    }

    [Fact]
    public async Task TryAcquireAsync_KeysThatOnlyDifferInCase_OnACaseInsensitiveStore_ShouldBeIndependent()
    {
        // Like SQL Server with a case-insensitive collation, or the File System provider on Windows.
        var caseInsensitiveStore = new CaseInsensitiveProvider(provider);
        SemaphoreFactory factory = CreateFactory(provider: caseInsensitiveStore);

        await using SemaphoreLease? lower = await factory.TryAcquireAsync("order-a");
        await using SemaphoreLease? upper = await factory.TryAcquireAsync("Order-A");
        await using SemaphoreLease? allUpper = await factory.TryAcquireAsync("ORDER-A");

        lower.ShouldNotBeNull();
        upper.ShouldNotBeNull("a key that differs only in case is another lock, also in a store that ignores case");
        allUpper.ShouldNotBeNull();
    }

    [Fact]
    public async Task Lease_IsNotReentrant()
    {
        SemaphoreFactory factory = CreateFactory();
        await using SemaphoreLease? lease = await factory.TryAcquireAsync("order:123");

        // The same caller asks again. A lease is not re-entrant, so it does not get a second slot.
        SemaphoreLease? again = await factory.TryAcquireAsync("order:123", TimeSpan.FromMilliseconds(50));

        lease.ShouldNotBeNull();
        again.ShouldBeNull();
    }

    [Fact]
    public async Task DisposeAsync_OfLease_ShouldReleaseTheKey()
    {
        SemaphoreFactory factory = CreateFactory();
        SemaphoreLease lease = (await factory.TryAcquireAsync("order:123")).ShouldNotBeNull();

        await lease.DisposeAsync();

        lease.IsDisposed.ShouldBeTrue();
        lease.IsLost.ShouldBeFalse("a release is not a loss");
        (await provider.IsHoldingAsync(lease.SemaphoreName, lease.HolderId)).ShouldBeFalse();
        await using SemaphoreLease? next = await factory.TryAcquireAsync("order:123");
        next.ShouldNotBeNull();
    }

    [Fact]
    public async Task Dispose_OfLease_Synchronous_ShouldReleaseTheKey()
    {
        SemaphoreFactory factory = CreateFactory();
        SemaphoreLease lease = (await factory.TryAcquireAsync("order:123")).ShouldNotBeNull();

        lease.Dispose();

        (await provider.IsHoldingAsync(lease.SemaphoreName, lease.HolderId)).ShouldBeFalse();
    }

    [Fact]
    public async Task DisposeAsync_OfLeaseTwice_ShouldReleaseOnce()
    {
        Mock<IFencingTokenSemaphoreProvider> mock = CreateAcquiringMock();
        SemaphoreFactory factory = CreateFactory(provider: mock.Object);
        SemaphoreLease lease = (await factory.TryAcquireAsync("order:123")).ShouldNotBeNull();

        await Task.WhenAll(lease.DisposeAsync().AsTask(), lease.DisposeAsync().AsTask());
        await lease.DisposeAsync();

        mock.Verify(p => p.ReleaseAsync(lease.SemaphoreName, lease.HolderId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TryAcquireAsync_WithMaxCount_ShouldAllowThatManyHoldersOfOneKey()
    {
        SemaphoreFactory factory = CreateFactory(options => options.MaxCount = 2);

        await using SemaphoreLease? first = await factory.TryAcquireAsync("tenant:7");
        await using SemaphoreLease? second = await factory.TryAcquireAsync("tenant:7");
        SemaphoreLease? third = await factory.TryAcquireAsync("tenant:7");

        first.ShouldNotBeNull();
        second.ShouldNotBeNull();
        third.ShouldBeNull();
        (await factory.GetSemaphoreInfoAsync("tenant:7")).CurrentCount.ShouldBe(2);
    }

    [Fact]
    public async Task FencingToken_ShouldIncreaseWithEachAcquisitionOfAKey()
    {
        SemaphoreFactory processA = CreateFactory();
        SemaphoreFactory processB = CreateFactory();
        var tokens = new List<long>();

        for (int round = 0; round < 3; round++)
        {
            foreach (SemaphoreFactory factory in new[] { processA, processB })
            {
                await using SemaphoreLease lease = (await factory.TryAcquireAsync("order:123")).ShouldNotBeNull();
                tokens.Add(lease.FencingToken.ShouldNotBeNull());
            }
        }

        for (int i = 1; i < tokens.Count; i++)
            tokens[i].ShouldBeGreaterThan(tokens[i - 1]);
    }

    [Fact]
    public async Task FencingToken_WithProviderWithoutTokens_ShouldBeNull()
    {
        var mock = new Mock<ISemaphoreProvider>();
        mock.Setup(p => p.TryAcquireAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        SemaphoreFactory factory = CreateFactory(provider: mock.Object);

        await using SemaphoreLease lease = (await factory.TryAcquireAsync("order:123")).ShouldNotBeNull();

        lease.FencingToken.ShouldBeNull();
    }

    [Fact]
    public async Task TryAcquireAsync_WithTimeout_WhenAnotherCallerInTheProcessReleases_ShouldGetTheKeyWithoutPolling()
    {
        // The acquisition interval is far longer than the test: the waiter can only get the key through the
        // hand-off inside the process.
        SemaphoreFactory factory = CreateFactory(options => options.AcquisitionInterval = TimeSpan.FromHours(1));
        SemaphoreLease first = (await factory.TryAcquireAsync("order:123")).ShouldNotBeNull();

        Task<SemaphoreLease?> waiter = factory.TryAcquireAsync("order:123", waitTimeout);
        await Task.Delay(50);
        waiter.IsCompleted.ShouldBeFalse();

        await first.DisposeAsync();

        await using SemaphoreLease? second = await waiter.WaitAsync(waitTimeout);
        second.ShouldNotBeNull();
    }

    [Fact]
    public async Task TryAcquireAsync_WithTimeout_WhenAnotherProcessReleases_ShouldGetTheKeyByPolling()
    {
        SemaphoreFactory processA = CreateFactory();
        SemaphoreFactory processB = CreateFactory(options => options.AcquisitionInterval = TimeSpan.FromMilliseconds(20));
        SemaphoreLease leaseA = (await processA.TryAcquireAsync("order:123")).ShouldNotBeNull();

        Task<SemaphoreLease?> waiter = processB.TryAcquireAsync("order:123", waitTimeout);
        await Task.Delay(100);
        waiter.IsCompleted.ShouldBeFalse();

        await leaseA.DisposeAsync();

        await using SemaphoreLease? leaseB = await waiter.WaitAsync(waitTimeout);
        leaseB.ShouldNotBeNull();
    }

    [Fact]
    public async Task TryAcquireAsync_WithTimeout_WhenTheKeyStaysHeld_ShouldReturnNullAfterTheTimeout()
    {
        SemaphoreFactory processA = CreateFactory();
        SemaphoreFactory processB = CreateFactory(options => options.AcquisitionInterval = TimeSpan.FromMilliseconds(20));
        await using SemaphoreLease? leaseA = await processA.TryAcquireAsync("order:123");

        SemaphoreLease? leaseB = await processB.TryAcquireAsync("order:123", TimeSpan.FromMilliseconds(200));

        leaseB.ShouldBeNull();
        processB.LocalKeyCount.ShouldBe(0);
    }

    [Fact]
    public async Task TryAcquireAsync_WithTimeout_WhenLocalWaitTimesOut_ShouldReturnNull()
    {
        var clock = new FakeTimeProvider();
        var clockedProvider = new InMemorySemaphoreProvider(NullLogger<InMemorySemaphoreProvider>.Instance, clock);
        SemaphoreFactory factory = CreateFactory(provider: clockedProvider, clock: clock);
        await using SemaphoreLease? first = await factory.TryAcquireAsync("order:123");

        Task<SemaphoreLease?> waiter = factory.TryAcquireAsync("order:123", TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(5));

        (await waiter.WaitAsync(waitTimeout)).ShouldBeNull();
        factory.LocalKeyCount.ShouldBe(1, "only the first lease uses the key now");
    }

    [Fact]
    public async Task AcquireAsync_ShouldWaitUntilTheKeyIsFree()
    {
        SemaphoreFactory factory = CreateFactory();
        SemaphoreLease first = (await factory.TryAcquireAsync("order:123")).ShouldNotBeNull();

        Task<SemaphoreLease> waiter = factory.AcquireAsync("order:123");
        await Task.Delay(50);
        waiter.IsCompleted.ShouldBeFalse();

        await first.DisposeAsync();

        await using SemaphoreLease second = await waiter.WaitAsync(waitTimeout);
        second.Key.ShouldBe("order:123");
    }

    [Fact]
    public async Task AcquireAsync_WhenCancelled_ShouldThrowAndLeaveNoLocalState()
    {
        SemaphoreFactory factory = CreateFactory();
        await using SemaphoreLease? first = await factory.TryAcquireAsync("order:123");
        using var cts = new CancellationTokenSource();

        Task<SemaphoreLease> waiter = factory.AcquireAsync("order:123", cts.Token);
        await Task.Delay(50);
        await cts.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => waiter.WaitAsync(waitTimeout));
        factory.LocalKeyCount.ShouldBe(1, "only the first lease uses the key now");
    }

    [Fact]
    public async Task TryAcquireAsync_WithCancelledToken_ShouldThrowWithoutAcquiring()
    {
        SemaphoreFactory factory = CreateFactory();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => factory.TryAcquireAsync("order:123", cts.Token));

        (await factory.GetSemaphoreInfoAsync("order:123")).CurrentCount.ShouldBe(0);
        factory.LocalKeyCount.ShouldBe(0);
    }

    [Fact]
    public async Task ManyKeys_AfterAllLeasesAreReleased_ShouldLeaveNoLocalState()
    {
        SemaphoreFactory factory = CreateFactory();

        for (int i = 0; i < 500; i++)
        {
            await using SemaphoreLease? lease = await factory.TryAcquireAsync($"order:{i}");
            lease.ShouldNotBeNull();
        }

        factory.LocalKeyCount.ShouldBe(0);
        factory.ActiveLeaseCount.ShouldBe(0);
    }

    [Fact]
    public async Task ConcurrentCallers_InTwoProcesses_ShouldNeverHoldOneKeyAtTheSameTime()
    {
        SemaphoreFactory processA = CreateFactory(options => options.AcquisitionInterval = TimeSpan.FromMilliseconds(5));
        SemaphoreFactory processB = CreateFactory(options => options.AcquisitionInterval = TimeSpan.FromMilliseconds(5));
        int inside = 0;
        int maxInside = 0;
        int completed = 0;

        async Task WorkAsync(SemaphoreFactory factory)
        {
            await using SemaphoreLease lease = await factory.AcquireAsync("order:123");
            int now = Interlocked.Increment(ref inside);
            InterlockedMax(ref maxInside, now);
            await Task.Delay(2);
            Interlocked.Decrement(ref inside);
            Interlocked.Increment(ref completed);
        }

        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => WorkAsync(i % 2 == 0 ? processA : processB)))
            .WaitAsync(TimeSpan.FromSeconds(30));

        completed.ShouldBe(40);
        maxInside.ShouldBe(1);
    }

    [Fact]
    public async Task ConcurrentCallers_WithMaxCount_ShouldNeverExceedMaxCount()
    {
        SemaphoreFactory processA = CreateFactory(options =>
        {
            options.MaxCount = 3;
            options.AcquisitionInterval = TimeSpan.FromMilliseconds(5);
        });
        SemaphoreFactory processB = CreateFactory(options =>
        {
            options.MaxCount = 3;
            options.AcquisitionInterval = TimeSpan.FromMilliseconds(5);
        });
        int inside = 0;
        int maxInside = 0;

        async Task WorkAsync(SemaphoreFactory factory)
        {
            await using SemaphoreLease lease = await factory.AcquireAsync("tenant:7");
            InterlockedMax(ref maxInside, Interlocked.Increment(ref inside));
            await Task.Delay(5);
            Interlocked.Decrement(ref inside);
        }

        await Task.WhenAll(Enumerable.Range(0, 30).Select(i => WorkAsync(i % 2 == 0 ? processA : processB)))
            .WaitAsync(TimeSpan.FromSeconds(30));

        maxInside.ShouldBeLessThanOrEqualTo(3);
    }

    [Fact]
    public async Task Heartbeats_ShouldKeepTheLeaseLongerThanTheHeartbeatTimeout()
    {
        var clock = new FakeTimeProvider();
        var clockedProvider = new InMemorySemaphoreProvider(NullLogger<InMemorySemaphoreProvider>.Instance, clock);
        SemaphoreFactory factory = CreateFactory(provider: clockedProvider, clock: clock);
        SemaphoreFactory otherProcess = CreateFactory(provider: clockedProvider, clock: clock);
        await using SemaphoreLease lease = (await factory.TryAcquireAsync("order:123")).ShouldNotBeNull();

        // Four heartbeat intervals: longer than the heartbeat timeout of 30 seconds.
        await clock.RunTicksAsync(lease.Renewal, TimeSpan.FromSeconds(10), ticks: 4);

        lease.IsLost.ShouldBeFalse();
        (await otherProcess.TryAcquireAsync("order:123")).ShouldBeNull();
    }

    [Fact]
    public async Task LostToken_WhenTheStoreNoLongerHasTheSlot_ShouldBeCancelled()
    {
        var clock = new FakeTimeProvider();
        var clockedProvider = new InMemorySemaphoreProvider(NullLogger<InMemorySemaphoreProvider>.Instance, clock);
        SemaphoreFactory factory = CreateFactory(provider: clockedProvider, clock: clock);
        await using SemaphoreLease lease = (await factory.TryAcquireAsync("order:123")).ShouldNotBeNull();

        // Something removes the slot from the store, for example an expiry while this process was paused.
        await clockedProvider.ReleaseAsync(lease.SemaphoreName, lease.HolderId);
        await clock.AdvanceAndWaitForTickAsync(lease.Renewal, TimeSpan.FromSeconds(10));

        await WaitForCancellationAsync(lease.LostToken);
        lease.IsLost.ShouldBeTrue();
        lease.IsDisposed.ShouldBeFalse();
    }

    [Fact]
    public async Task LostToken_WhenHeartbeatsFailForTheHeartbeatTimeout_ShouldBeCancelled()
    {
        var clock = new FakeTimeProvider();
        Mock<IFencingTokenSemaphoreProvider> mock = CreateAcquiringMock();
        mock.Setup(p => p.UpdateHeartbeatAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The store cannot be reached."));
        SemaphoreFactory factory = CreateFactory(options => options.MaxRetryAttempts = 0, mock.Object, clock);
        await using SemaphoreLease lease = (await factory.TryAcquireAsync("order:123")).ShouldNotBeNull();

        // Heartbeat interval 10 seconds, heartbeat timeout 30 seconds: two failures are survived.
        await clock.RunTicksAsync(lease.Renewal, TimeSpan.FromSeconds(10), ticks: 2);
        lease.IsLost.ShouldBeFalse();

        await clock.AdvanceAndWaitForTickAsync(lease.Renewal, TimeSpan.FromSeconds(10));

        await WaitForCancellationAsync(lease.LostToken);
        lease.IsLost.ShouldBeTrue();
    }

    [Fact]
    public async Task LostToken_CallbackThatDisposesTheLease_ShouldNotDeadlock()
    {
        var clock = new FakeTimeProvider();
        var clockedProvider = new InMemorySemaphoreProvider(NullLogger<InMemorySemaphoreProvider>.Instance, clock);
        SemaphoreFactory factory = CreateFactory(provider: clockedProvider, clock: clock);
        SemaphoreLease lease = (await factory.TryAcquireAsync("order:123")).ShouldNotBeNull();
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lease.LostToken.Register(() =>
        {
            // Blocking on purpose: the worst thing a callback can do.
            lease.Dispose();
            disposed.SetResult();
        });

        await clockedProvider.ReleaseAsync(lease.SemaphoreName, lease.HolderId);
        await clock.AdvanceAndWaitForTickAsync(lease.Renewal, TimeSpan.FromSeconds(10));

        await disposed.Task.WaitAsync(waitTimeout);
        lease.IsDisposed.ShouldBeTrue();
        factory.LocalKeyCount.ShouldBe(0);
    }

    [Fact]
    public async Task TryAcquireAsync_WhenTheStoreFails_ShouldThrowAndLeaveNoLocalState()
    {
        var mock = new Mock<IFencingTokenSemaphoreProvider>();
        mock.Setup(p => p.TryAcquireWithFencingTokenAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The store cannot be reached."));
        SemaphoreFactory factory = CreateFactory(options => options.MaxRetryAttempts = 2, mock.Object);

        await Should.ThrowAsync<InvalidOperationException>(() => factory.TryAcquireAsync("order:123"));

        factory.LocalKeyCount.ShouldBe(0);
        mock.Verify(p => p.TryAcquireWithFencingTokenAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
            It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Exactly(3));

        // The store may have given the slot before the failure, so the factory releases it.
        await TestHelpers.WaitForConditionAsync(
            () => mock.Invocations.Any(i => i.Method.Name == nameof(ISemaphoreProvider.ReleaseAsync)),
            waitTimeout,
            CancellationToken.None);
    }

    [Fact]
    public async Task TryAcquireAsync_WithTimeout_WhenTheStoreFails_ShouldThrowInsteadOfReturningNull()
    {
        var mock = new Mock<IFencingTokenSemaphoreProvider>();
        mock.Setup(p => p.TryAcquireWithFencingTokenAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The store cannot be reached."));
        SemaphoreFactory factory = CreateFactory(options => options.MaxRetryAttempts = 0, mock.Object);

        await Should.ThrowAsync<InvalidOperationException>(() => factory.TryAcquireAsync("order:123", waitTimeout));
    }

    [Fact]
    public async Task DisposeAsync_OfFactory_ShouldReleaseOpenLeasesAndRefuseNewAcquisitions()
    {
        SemaphoreFactory factory = CreateFactory();
        SemaphoreLease lease = (await factory.TryAcquireAsync("order:123")).ShouldNotBeNull();

        await factory.DisposeAsync();

        lease.IsDisposed.ShouldBeTrue();
        (await provider.IsHoldingAsync(lease.SemaphoreName, lease.HolderId)).ShouldBeFalse();
        await Should.ThrowAsync<ObjectDisposedException>(() => factory.TryAcquireAsync("order:123"));

        // Disposing the lease after the factory does nothing more.
        await lease.DisposeAsync();
    }

    [Fact]
    public async Task DisposeAsync_OfFactory_ShouldEndWaitingCallers()
    {
        SemaphoreFactory factory = CreateFactory();
        await using SemaphoreLease? lease = await factory.TryAcquireAsync("order:123");
        Task<SemaphoreLease> waiter = factory.AcquireAsync("order:123");
        await Task.Delay(50);

        await factory.DisposeAsync();

        await Should.ThrowAsync<ObjectDisposedException>(() => waiter.WaitAsync(waitTimeout));
    }

    [Fact]
    public async Task GetSemaphoreInfoAsync_ShouldReportTheHoldersOfTheKey()
    {
        SemaphoreFactory factory = CreateFactory(options => options.Metadata["instance"] = "a");
        await using SemaphoreLease lease = (await factory.TryAcquireAsync("order:123")).ShouldNotBeNull();

        SemaphoreInfo info = await factory.GetSemaphoreInfoAsync("order:123");

        info.SemaphoreName.ShouldBe(lease.SemaphoreName);
        info.MaxCount.ShouldBe(1);
        info.CurrentCount.ShouldBe(1);
        SemaphoreHolder holder = info.Holders.ShouldHaveSingleItem();
        holder.HolderId.ShouldBe(lease.HolderId);
        holder.Metadata["instance"].ShouldBe("a");
        holder.FencingToken.ShouldBe(lease.FencingToken);
    }

    [Fact]
    public async Task HolderId_ShouldStartWithTheConfiguredPrefixAndBeUniqueForEachLease()
    {
        SemaphoreFactory factory = CreateFactory(options => options.HolderId = "worker-1");

        await using SemaphoreLease a = (await factory.TryAcquireAsync("a")).ShouldNotBeNull();
        await using SemaphoreLease b = (await factory.TryAcquireAsync("b")).ShouldNotBeNull();

        a.HolderId.ShouldStartWith("worker-1-");
        b.HolderId.ShouldStartWith("worker-1-");
        a.HolderId.ShouldNotBe(b.HolderId);
        Should.NotThrow(() => ParameterValidation.ValidateHolderId(a.HolderId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task TryAcquireAsync_MissingKey_ShouldThrow(string? key)
    {
        SemaphoreFactory factory = CreateFactory();

        await Should.ThrowAsync<ArgumentException>(() => factory.TryAcquireAsync(key!));
    }

    [Fact]
    public async Task TryAcquireAsync_NegativeTimeout_ShouldThrow()
    {
        SemaphoreFactory factory = CreateFactory();

        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => factory.TryAcquireAsync("a", TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public async Task TryAcquireAsync_InfiniteTimeout_ShouldBeAllowed()
    {
        SemaphoreFactory factory = CreateFactory();

        await using SemaphoreLease? lease = await factory.TryAcquireAsync("a", Timeout.InfiniteTimeSpan);

        lease.ShouldNotBeNull();
    }

    [Fact]
    public void Constructor_InvalidOptions_ShouldThrow()
    {
        Should.Throw<ArgumentException>(() => CreateFactory(options => options.Name = "orders.v2"));
        Should.Throw<ArgumentException>(() => CreateFactory(options => options.Name = "Orders"));
        Should.Throw<ArgumentException>(() => CreateFactory(options => options.Name = "con"));
        Should.Throw<ArgumentException>(() => CreateFactory(options => options.MaxCount = 0));
        Should.Throw<ArgumentException>(() => CreateFactory(options => options.HeartbeatTimeout = options.HeartbeatInterval));
        Should.Throw<ArgumentException>(() => CreateFactory(options => options.AcquisitionInterval = TimeSpan.Zero));
        Should.Throw<ArgumentException>(() => CreateFactory(options => options.HolderId = new string('h', 201)));
    }

    private SemaphoreFactory CreateFactory(
        Action<SemaphoreFactoryOptions>? configure = null,
        ISemaphoreProvider? provider = null,
        TimeProvider? clock = null)
    {
        var options = new SemaphoreFactoryOptions { Name = "orders" };
        configure?.Invoke(options);

        var factory = new SemaphoreFactory(
            provider ?? this.provider,
            Options.Create(options),
            NullLogger<SemaphoreFactory>.Instance,
            clock ?? TimeProvider.System);
        factories.Add(factory);
        return factory;
    }

    /// <summary>
    /// A store that compares semaphore names without case: it lowercases each name before the inner provider sees it.
    /// </summary>
    private sealed class CaseInsensitiveProvider(InMemorySemaphoreProvider inner) : IFencingTokenSemaphoreProvider
    {
        private static string Fold(string semaphoreName) => semaphoreName.ToLowerInvariant();

        public Task<SemaphoreAcquireResult> TryAcquireWithFencingTokenAsync(string semaphoreName, string holderId, int maxCount,
            IReadOnlyDictionary<string, string> metadata, TimeSpan slotTimeout, CancellationToken cancellationToken = default) =>
            inner.TryAcquireWithFencingTokenAsync(Fold(semaphoreName), holderId, maxCount, metadata, slotTimeout, cancellationToken);

        public Task<bool> TryAcquireAsync(string semaphoreName, string holderId, int maxCount,
            IReadOnlyDictionary<string, string> metadata, TimeSpan slotTimeout, CancellationToken cancellationToken = default) =>
            inner.TryAcquireAsync(Fold(semaphoreName), holderId, maxCount, metadata, slotTimeout, cancellationToken);

        public Task ReleaseAsync(string semaphoreName, string holderId, CancellationToken cancellationToken = default) =>
            inner.ReleaseAsync(Fold(semaphoreName), holderId, cancellationToken);

        public Task<bool> UpdateHeartbeatAsync(string semaphoreName, string holderId,
            IReadOnlyDictionary<string, string> metadata, CancellationToken cancellationToken = default) =>
            inner.UpdateHeartbeatAsync(Fold(semaphoreName), holderId, metadata, cancellationToken);

        public Task<int> GetCurrentCountAsync(string semaphoreName, TimeSpan slotTimeout, CancellationToken cancellationToken = default) =>
            inner.GetCurrentCountAsync(Fold(semaphoreName), slotTimeout, cancellationToken);

        public Task<IReadOnlyList<SemaphoreHolder>> GetHoldersAsync(string semaphoreName, CancellationToken cancellationToken = default) =>
            inner.GetHoldersAsync(Fold(semaphoreName), cancellationToken);

        public Task<bool> IsHoldingAsync(string semaphoreName, string holderId, CancellationToken cancellationToken = default) =>
            inner.IsHoldingAsync(Fold(semaphoreName), holderId, cancellationToken);

        public Task<bool> HealthCheckAsync(CancellationToken cancellationToken = default) => inner.HealthCheckAsync(cancellationToken);

        public void Dispose()
        {
            // The test class disposes the inner provider.
        }
    }

    private static Mock<IFencingTokenSemaphoreProvider> CreateAcquiringMock()
    {
        var mock = new Mock<IFencingTokenSemaphoreProvider>();
        mock.Setup(p => p.TryAcquireWithFencingTokenAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SemaphoreAcquireResult.Success(7));
        mock.Setup(p => p.UpdateHeartbeatAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        return mock;
    }

    private static async Task WaitForCancellationAsync(CancellationToken token)
    {
        // The lost token is cancelled on the thread pool, a moment after the heartbeat that found the loss.
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token).WaitAsync(waitTimeout);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current = Volatile.Read(ref target);
        while (value > current)
        {
            int previous = Interlocked.CompareExchange(ref target, value, current);
            if (previous == current)
                return;
            current = previous;
        }
    }
}
