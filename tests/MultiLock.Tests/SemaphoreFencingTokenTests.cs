using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using MultiLock.InMemory;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

/// <summary>
/// Tests for the fencing token of a semaphore slot, with the In-Memory provider.
/// </summary>
public class SemaphoreFencingTokenTests : IAsyncLifetime
{
    private const string semaphoreName = "fencing-semaphore";
    private static readonly TimeSpan waitTimeout = TimeSpan.FromSeconds(30);
    private static readonly Dictionary<string, string> noMetadata = [];

    private readonly ILoggerFactory loggerFactory;
    private readonly InMemorySemaphoreProvider provider;
    private readonly List<SemaphoreService> services = [];

    public SemaphoreFencingTokenTests()
    {
        loggerFactory = LoggerFactory.Create(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Error));
        provider = new InMemorySemaphoreProvider(loggerFactory.CreateLogger<InMemorySemaphoreProvider>());
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (SemaphoreService service in services)
            await service.DisposeAsync();
        provider.Dispose();
        loggerFactory.Dispose();
    }

    [Fact]
    public async Task FencingToken_AcrossAcquireReleaseAcquire_ShouldIncrease()
    {
        SemaphoreService service = CreateService();

        (await service.TryAcquireAsync()).ShouldBeTrue();
        long first = service.FencingToken.ShouldNotBeNull();

        await service.ReleaseAsync();
        service.FencingToken.ShouldBeNull("a service that holds no slot has no token");

        (await service.TryAcquireAsync()).ShouldBeTrue();
        long second = service.FencingToken.ShouldNotBeNull();

        second.ShouldBeGreaterThan(first);
    }

    [Fact]
    public async Task FencingToken_AcrossTwoServiceInstances_ShouldIncrease()
    {
        SemaphoreService serviceA = CreateService();
        SemaphoreService serviceB = CreateService();
        var tokens = new List<long>();

        // The two instances take the lock in turns. Each acquisition must have a larger token than
        // all acquisitions before it, whichever instance made them.
        for (int round = 0; round < 3; round++)
        {
            foreach (SemaphoreService service in new[] { serviceA, serviceB })
            {
                (await service.TryAcquireAsync()).ShouldBeTrue();
                tokens.Add(service.FencingToken.ShouldNotBeNull());
                await service.ReleaseAsync();
            }
        }

        tokens.Count.ShouldBe(6);
        for (int i = 1; i < tokens.Count; i++)
            tokens[i].ShouldBeGreaterThan(tokens[i - 1]);
    }

    [Fact]
    public async Task FencingToken_WhileOtherInstanceHoldsTheLock_ShouldNotBeIssued()
    {
        SemaphoreService serviceA = CreateService();
        SemaphoreService serviceB = CreateService();

        (await serviceA.TryAcquireAsync()).ShouldBeTrue();
        long tokenA = serviceA.FencingToken.ShouldNotBeNull();

        (await serviceB.TryAcquireAsync()).ShouldBeFalse();
        serviceB.FencingToken.ShouldBeNull();

        // The failed attempt of B did not use a token and did not change the token of A.
        serviceA.FencingToken.ShouldBe(tokenA);
        await serviceA.ReleaseAsync();
        (await serviceB.TryAcquireAsync()).ShouldBeTrue();
        serviceB.FencingToken.ShouldNotBeNull().ShouldBeGreaterThan(tokenA);
    }

    [Fact]
    public async Task FencingToken_OverHeartbeats_ShouldStayTheSame()
    {
        var countingProvider = new HeartbeatCountingProvider(provider);
        SemaphoreService service = CreateService(countingProvider, heartbeatInterval: TimeSpan.FromMilliseconds(20));

        await using SemaphoreAcquisition? scope = await service.AcquireScopeAsync();
        scope.ShouldNotBeNull();
        long token = scope.FencingToken.ShouldNotBeNull();

        // Wait for real heartbeats of the service, not for a fixed time.
        await countingProvider.WaitForHeartbeatsAsync(5, waitTimeout);

        service.IsHolding.ShouldBeTrue();
        service.FencingToken.ShouldBe(token);
        service.CurrentStatus.FencingToken.ShouldBe(token);
        scope.FencingToken.ShouldBe(token);

        IReadOnlyList<SemaphoreHolder> holders = await provider.GetHoldersAsync(semaphoreName);
        holders.ShouldHaveSingleItem().FencingToken.ShouldBe(token);
    }

    [Fact]
    public async Task FencingToken_AfterLostSlotAndNewAcquisition_ShouldBeLarger()
    {
        SemaphoreService service = CreateService(heartbeatInterval: TimeSpan.FromMilliseconds(20));

        (await service.TryAcquireAsync()).ShouldBeTrue();
        long first = service.FencingToken.ShouldNotBeNull();

        // Subscribe before the slot is taken away, so that the LostSlot event cannot be missed.
        using var cts = new CancellationTokenSource(waitTimeout);
        var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task lostSlot = WaitForLostSlotAsync(service, subscribed, cts.Token);
        await subscribed.Task.WaitAsync(waitTimeout);

        // The slot expires in the store and another holder takes it, as after a long pause.
        await provider.ReleaseAsync(semaphoreName, service.HolderId);
        SemaphoreAcquireResult other = await provider.TryAcquireWithFencingTokenAsync(
            semaphoreName, "other-holder", 1, noMetadata, TimeSpan.FromMinutes(5));
        other.Acquired.ShouldBeTrue();
        long otherToken = other.FencingToken.ShouldNotBeNull();
        otherToken.ShouldBeGreaterThan(first);

        // The next heartbeat of the service finds that the slot is lost.
        await lostSlot;
        service.IsHolding.ShouldBeFalse();
        service.FencingToken.ShouldBeNull();

        await provider.ReleaseAsync(semaphoreName, "other-holder");
        (await service.TryAcquireAsync()).ShouldBeTrue();
        long second = service.FencingToken.ShouldNotBeNull();

        second.ShouldBeGreaterThan(otherToken);
    }

    [Fact]
    public async Task AcquireScopeAsync_ScopeAndStatus_ShouldReportTheSameToken()
    {
        SemaphoreService service = CreateService();

        SemaphoreAcquisition? scope = await service.AcquireScopeAsync();
        scope.ShouldNotBeNull();
        long token = scope.FencingToken.ShouldNotBeNull();

        service.CurrentStatus.FencingToken.ShouldBe(token);
        service.FencingToken.ShouldBe(token);
        ((ISemaphoreService)service).FencingToken.ShouldBe(token);

        SemaphoreInfo? info = await service.GetSemaphoreInfoAsync();
        info.ShouldNotBeNull();
        info.Holders.ShouldHaveSingleItem().FencingToken.ShouldBe(token);

        await scope.DisposeAsync();

        // The scope keeps the token of its own acquisition; the service has no slot now.
        scope.FencingToken.ShouldBe(token);
        service.FencingToken.ShouldBeNull();

        await using SemaphoreAcquisition? nextScope = await service.AcquireScopeAsync();
        nextScope.ShouldNotBeNull();
        nextScope.FencingToken.ShouldNotBeNull().ShouldBeGreaterThan(token);
        scope.FencingToken.ShouldBe(token);
    }

    [Fact]
    public async Task WaitForSlotAsync_WhenSlotAcquired_ServiceReportsToken()
    {
        SemaphoreService serviceA = CreateService();
        SemaphoreService serviceB = CreateService(acquisitionInterval: TimeSpan.FromMilliseconds(20));

        (await serviceA.TryAcquireAsync()).ShouldBeTrue();
        long tokenA = serviceA.FencingToken.ShouldNotBeNull();

        Task waiter = serviceB.WaitForSlotAsync();
        await serviceA.ReleaseAsync();
        await waiter.WaitAsync(waitTimeout);

        serviceB.FencingToken.ShouldNotBeNull().ShouldBeGreaterThan(tokenA);
    }

    [Fact]
    public async Task TryAcquireAsync_WithAutoStartWhenSemaphoreIsFull_ShouldReturnFalseWithoutToken()
    {
        // Arrange: another holder has the only slot.
        (await provider.TryAcquireAsync(semaphoreName, "other-holder", 1, noMetadata, TimeSpan.FromMinutes(5)))
            .ShouldBeTrue();
        SemaphoreService service = CreateService(autoStart: true);

        // Act
        bool acquired = await service.TryAcquireAsync();

        // Assert
        acquired.ShouldBeFalse();
        service.FencingToken.ShouldBeNull();
        service.CurrentStatus.FencingToken.ShouldBeNull();
    }

    [Fact]
    public async Task FencingToken_WithAutoStart_IsAvailableOnServiceAndScope()
    {
        SemaphoreService service = CreateService(autoStart: true);

        await service.StartAsync();
        await service.WaitForSlotAsync().WaitAsync(waitTimeout);

        long token = service.FencingToken.ShouldNotBeNull();

        // With AutoStart = true the slot belongs to the service. A scope reports the token of the
        // slot that the service holds, and it does not make a new acquisition.
        SemaphoreAcquisition? scope = await service.AcquireScopeAsync();
        scope.ShouldNotBeNull();
        scope.FencingToken.ShouldBe(token);
    }

    [Fact]
    public async Task FencingToken_WhenAcquireIsRetriedAfterTransientFailure_ShouldBeTheTokenOfTheSlot()
    {
        // The first count call after the acquire fails, so the service acquires a second time. The
        // second call is a renewal and must return the token of the first call.
        var flakyProvider = new HeartbeatCountingProvider(provider) { CountFailures = 1 };
        SemaphoreService service = CreateService(flakyProvider);

        (await service.TryAcquireAsync()).ShouldBeTrue();
        long token = service.FencingToken.ShouldNotBeNull();

        flakyProvider.AcquireCalls.ShouldBe(2);
        IReadOnlyList<SemaphoreHolder> holders = await provider.GetHoldersAsync(semaphoreName);
        holders.ShouldHaveSingleItem().FencingToken.ShouldBe(token);

        // No token was used for the renewal: the next acquisition gets the next number.
        await service.ReleaseAsync();
        (await service.TryAcquireAsync()).ShouldBeTrue();
        service.FencingToken.ShouldBe(token + 1);
    }

    [Fact]
    public async Task FencingToken_WithProviderThatHasNoTokens_ShouldBeNull()
    {
        // A provider that implements only ISemaphoreProvider continues to work, without a token.
        var mockProvider = new Mock<ISemaphoreProvider>();
        mockProvider.Setup(p => p.TryAcquireAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        mockProvider.Setup(p => p.GetCurrentCountAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);

        await using var service = new SemaphoreService(
            mockProvider.Object,
            Options.Create(new SemaphoreOptions { SemaphoreName = semaphoreName, MaxCount = 1, AutoStart = false }),
            NullLogger<SemaphoreService>.Instance);

        await using SemaphoreAcquisition? scope = await service.AcquireScopeAsync();

        scope.ShouldNotBeNull();
        scope.FencingToken.ShouldBeNull();
        service.IsHolding.ShouldBeTrue();
        service.FencingToken.ShouldBeNull();
        service.CurrentStatus.FencingToken.ShouldBeNull();
    }

    [Fact]
    public async Task Provider_RenewalOfLiveSlot_ShouldKeepToken()
    {
        SemaphoreAcquireResult first = await provider.TryAcquireWithFencingTokenAsync(
            semaphoreName, "holder-1", 1, noMetadata, TimeSpan.FromMinutes(5));
        SemaphoreAcquireResult renewal = await provider.TryAcquireWithFencingTokenAsync(
            semaphoreName, "holder-1", 1, noMetadata, TimeSpan.FromMinutes(5));
        (await provider.UpdateHeartbeatAsync(semaphoreName, "holder-1", noMetadata)).ShouldBeTrue();
        SemaphoreAcquireResult afterHeartbeat = await provider.TryAcquireWithFencingTokenAsync(
            semaphoreName, "holder-1", 1, noMetadata, TimeSpan.FromMinutes(5));

        first.Acquired.ShouldBeTrue();
        first.FencingToken.ShouldNotBeNull();
        renewal.ShouldBe(first);
        afterHeartbeat.ShouldBe(first);
    }

    [Fact]
    public async Task FencingToken_TwoServicesWithTheSameHolderId_ShareSlotAndToken()
    {
        // The store identifies a holder by its ID. Two services with the same ID are one holder:
        // the second acquire is a renewal of the slot of the first and has the same token. This
        // is the reason that holder IDs must be unique, and this test documents it.
        SemaphoreService serviceA = CreateService(holderId: "same-holder");
        SemaphoreService serviceB = CreateService(holderId: "same-holder");

        (await serviceA.TryAcquireAsync()).ShouldBeTrue();
        (await serviceB.TryAcquireAsync()).ShouldBeTrue();

        serviceB.FencingToken.ShouldBe(serviceA.FencingToken.ShouldNotBeNull());
        (await provider.GetCurrentCountAsync(semaphoreName, TimeSpan.FromMinutes(5))).ShouldBe(1);
    }

    [Fact]
    public async Task Provider_WhenSemaphoreFull_ShouldReturnNoToken()
    {
        await provider.TryAcquireWithFencingTokenAsync(semaphoreName, "holder-1", 1, noMetadata, TimeSpan.FromMinutes(5));

        SemaphoreAcquireResult result = await provider.TryAcquireWithFencingTokenAsync(
            semaphoreName, "holder-2", 1, noMetadata, TimeSpan.FromMinutes(5));

        result.ShouldBe(SemaphoreAcquireResult.NotAcquired);
        result.Acquired.ShouldBeFalse();
        result.FencingToken.ShouldBeNull();
    }

    [Fact]
    public async Task Provider_ReacquireAfterSlotExpired_ShouldIssueLargerToken()
    {
        // Only this first call uses a short timeout. The slot is expired when its last heartbeat
        // is older than the timeout of the call that looks at it.
        var shortTimeout = TimeSpan.FromMilliseconds(1);
        SemaphoreAcquireResult first = await provider.TryAcquireWithFencingTokenAsync(
            semaphoreName, "holder-1", 1, noMetadata, TimeSpan.FromMinutes(5));

        await TestHelpers.WaitForConditionAsync(
            () => provider.GetCurrentCountAsync(semaphoreName, shortTimeout).GetAwaiter().GetResult() == 0,
            waitTimeout,
            CancellationToken.None);

        // The same holder comes back after its slot expired. This is a new acquisition.
        SemaphoreAcquireResult second = await provider.TryAcquireWithFencingTokenAsync(
            semaphoreName, "holder-1", 1, noMetadata, shortTimeout);

        second.Acquired.ShouldBeTrue();
        second.FencingToken.ShouldNotBeNull().ShouldBeGreaterThan(first.FencingToken.ShouldNotBeNull());
    }

    [Fact]
    public async Task Provider_TokensOfEachSemaphore_Increase_WhenSemaphoresAreMixed()
    {
        // The contract asks only that the tokens of each name increase. The tokens of different
        // names may come from one counter, so do not expect a name to start at 1.
        var lastTokens = new Dictionary<string, long>();
        string[] order = ["semaphore-a", "semaphore-a", "semaphore-b", "semaphore-a", "semaphore-b", "semaphore-c"];

        foreach (string name in order)
        {
            SemaphoreAcquireResult result = await provider.TryAcquireWithFencingTokenAsync(
                name, "holder", 1, noMetadata, TimeSpan.FromMinutes(5));
            await provider.ReleaseAsync(name, "holder");

            long token = result.FencingToken.ShouldNotBeNull();
            token.ShouldBeGreaterThan(lastTokens.GetValueOrDefault(name));
            lastTokens[name] = token;
        }
    }

    [Fact]
    public async Task Provider_ConcurrentAcquisitions_ShouldGetDistinctTokens()
    {
        const int holders = 50;

        SemaphoreAcquireResult[] results = await Task.WhenAll(Enumerable.Range(0, holders).Select(i => Task.Run(() =>
            provider.TryAcquireWithFencingTokenAsync(semaphoreName, $"holder-{i}", holders, noMetadata, TimeSpan.FromMinutes(5)))));

        results.ShouldAllBe(r => r.Acquired && r.FencingToken != null);
        results.Select(r => r.FencingToken!.Value).Distinct().Count().ShouldBe(holders);
    }

    [Fact]
    public void SemaphoreStatus_Holding_WithToken_ShouldCarryToken()
    {
        SemaphoreStatus.Holding(1, 1, 42).FencingToken.ShouldBe(42);
        SemaphoreStatus.Holding(1, 1, null).FencingToken.ShouldBeNull();
        SemaphoreStatus.Holding(1, 1).FencingToken.ShouldBeNull();
        SemaphoreStatus.Waiting(1, 1, null).FencingToken.ShouldBeNull();
        SemaphoreStatus.Unknown(1).FencingToken.ShouldBeNull();
    }

    [Fact]
    public void SemaphoreAcquireResult_Factories_ShouldSetValues()
    {
        SemaphoreAcquireResult.NotAcquired.ShouldBe(new SemaphoreAcquireResult(false, null));
        SemaphoreAcquireResult.Success(7).ShouldBe(new SemaphoreAcquireResult(true, 7));
        SemaphoreAcquireResult.Success(null).ShouldBe(new SemaphoreAcquireResult(true, null));
    }

    [Fact]
    public async Task SemaphoreAcquisition_PublicConstructors_ShouldSetToken()
    {
        SemaphoreAcquireResult result = await provider.TryAcquireWithFencingTokenAsync(
            semaphoreName, "holder-1", 1, noMetadata, TimeSpan.FromMinutes(5));

        await using (var withToken = new SemaphoreAcquisition(
            provider, semaphoreName, "holder-1", DateTimeOffset.UtcNow, noMetadata, result.FencingToken, null))
        {
            withToken.FencingToken.ShouldBe(result.FencingToken);
            withToken.FencingToken.ShouldNotBeNull();
        }

        // The constructor of earlier versions still exists and gives no token.
        (await provider.TryAcquireAsync(semaphoreName, "holder-1", 1, noMetadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        await using var withoutToken = new SemaphoreAcquisition(
            provider, semaphoreName, "holder-1", DateTimeOffset.UtcNow, noMetadata);
        withoutToken.FencingToken.ShouldBeNull();
    }

    [Fact]
    public void ISemaphoreService_DefaultFencingToken_ShouldComeFromCurrentStatus()
    {
        // An ISemaphoreService implementation from before this member existed gets the default.
        var mockService = new Mock<ISemaphoreService> { CallBase = true };
        mockService.SetupGet(s => s.CurrentStatus).Returns(SemaphoreStatus.Holding(1, 1, 99));

        mockService.Object.FencingToken.ShouldBe(99);
    }

    private static async Task WaitForLostSlotAsync(
        SemaphoreService service,
        TaskCompletionSource subscribed,
        CancellationToken cancellationToken)
    {
        await foreach (SemaphoreChangedEventArgs change in service.GetStatusChangesAsyncCore(cancellationToken, subscribed))
        {
            if (change.LostSlot)
                return;
        }
    }

    private SemaphoreService CreateService(
        ISemaphoreProvider? semaphoreProvider = null,
        bool autoStart = false,
        TimeSpan? heartbeatInterval = null,
        TimeSpan? acquisitionInterval = null,
        string? holderId = null)
    {
        var service = new SemaphoreService(
            semaphoreProvider ?? provider,
            Options.Create(new SemaphoreOptions
            {
                SemaphoreName = semaphoreName,
                MaxCount = 1,
                AutoStart = autoStart,
                HolderId = holderId,
                HeartbeatInterval = heartbeatInterval ?? TimeSpan.FromSeconds(10),
                // Far longer than the test runs, so that a late timer does not make a slot expire.
                HeartbeatTimeout = TimeSpan.FromMinutes(5),
                AcquisitionInterval = acquisitionInterval ?? TimeSpan.FromMilliseconds(50),
                RetryBaseDelay = TimeSpan.FromMilliseconds(1),
                RetryMaxDelay = TimeSpan.FromMilliseconds(10)
            }),
            loggerFactory.CreateLogger<SemaphoreService>());
        services.Add(service);
        return service;
    }

    /// <summary>
    /// Passes all calls to another provider, counts heartbeats and acquire calls, and can make the
    /// count call fail. It implements <see cref="IFencingTokenSemaphoreProvider"/>, so that it does
    /// not hide the tokens of the inner provider.
    /// </summary>
    private sealed class HeartbeatCountingProvider(InMemorySemaphoreProvider inner) : IFencingTokenSemaphoreProvider
    {
        private readonly object gate = new();
        private readonly List<(int Target, TaskCompletionSource Reached)> waiters = [];
        private int heartbeats;
        private int acquireCalls;
        private int countFailures;

        public int AcquireCalls => Volatile.Read(ref acquireCalls);

        public int CountFailures
        {
            init => countFailures = value;
        }

        public Task WaitForHeartbeatsAsync(int count, TimeSpan timeout)
        {
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate)
            {
                int target = heartbeats + count;
                waiters.Add((target, reached));
            }

            return reached.Task.WaitAsync(timeout);
        }

        public Task<SemaphoreAcquireResult> TryAcquireWithFencingTokenAsync(
            string semaphoreName, string holderId, int maxCount, IReadOnlyDictionary<string, string> metadata,
            TimeSpan slotTimeout, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref acquireCalls);
            return inner.TryAcquireWithFencingTokenAsync(semaphoreName, holderId, maxCount, metadata, slotTimeout, cancellationToken);
        }

        public Task<bool> TryAcquireAsync(
            string semaphoreName, string holderId, int maxCount, IReadOnlyDictionary<string, string> metadata,
            TimeSpan slotTimeout, CancellationToken cancellationToken = default) =>
            inner.TryAcquireAsync(semaphoreName, holderId, maxCount, metadata, slotTimeout, cancellationToken);

        public Task ReleaseAsync(string semaphoreName, string holderId, CancellationToken cancellationToken = default) =>
            inner.ReleaseAsync(semaphoreName, holderId, cancellationToken);

        public async Task<bool> UpdateHeartbeatAsync(
            string semaphoreName, string holderId, IReadOnlyDictionary<string, string> metadata,
            CancellationToken cancellationToken = default)
        {
            bool updated = await inner.UpdateHeartbeatAsync(semaphoreName, holderId, metadata, cancellationToken);

            lock (gate)
            {
                heartbeats++;
                foreach ((int target, TaskCompletionSource reached) in waiters)
                {
                    if (heartbeats >= target)
                        reached.TrySetResult();
                }
            }

            return updated;
        }

        public Task<int> GetCurrentCountAsync(string semaphoreName, TimeSpan slotTimeout, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Decrement(ref countFailures) >= 0)
                throw new InvalidOperationException("transient failure");

            return inner.GetCurrentCountAsync(semaphoreName, slotTimeout, cancellationToken);
        }

        public Task<IReadOnlyList<SemaphoreHolder>> GetHoldersAsync(string semaphoreName, CancellationToken cancellationToken = default) =>
            inner.GetHoldersAsync(semaphoreName, cancellationToken);

        public Task<bool> IsHoldingAsync(string semaphoreName, string holderId, CancellationToken cancellationToken = default) =>
            inner.IsHoldingAsync(semaphoreName, holderId, cancellationToken);

        public Task<bool> HealthCheckAsync(CancellationToken cancellationToken = default) =>
            inner.HealthCheckAsync(cancellationToken);

        public void Dispose()
        {
            // The test owns the inner provider.
        }
    }
}
