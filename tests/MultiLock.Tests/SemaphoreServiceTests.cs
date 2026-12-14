using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Moq;
using MultiLock.InMemory;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

public class SemaphoreServiceTests : IAsyncLifetime
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(50);

    private readonly ILoggerFactory loggerFactory;
    private readonly InMemorySemaphoreProvider provider;
    private SemaphoreService? service;

    // The tests of heartbeats, acquisition attempts and wait timeouts run a service and a provider on this
    // fake clock, so that they control each tick instead of waiting for real time to pass.
    private readonly FakeTimeProvider clock = new();
    private readonly InMemorySemaphoreProvider clockProvider;

    public SemaphoreServiceTests()
    {
        loggerFactory = LoggerFactory.Create(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Warning));
        provider = new InMemorySemaphoreProvider(loggerFactory.CreateLogger<InMemorySemaphoreProvider>());
        clockProvider = new InMemorySemaphoreProvider(loggerFactory.CreateLogger<InMemorySemaphoreProvider>(), clock);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (service != null)
            await service.DisposeAsync();
        provider.Dispose();
        clockProvider.Dispose();
        loggerFactory.Dispose();
    }

    [Fact]
    public async Task TryAcquireAsync_WhenSemaphoreEmpty_ShouldSucceed()
    {
        // Arrange
        service = CreateService("test-semaphore", 3);

        // Act
        bool acquired = await service.TryAcquireAsync();

        // Assert
        acquired.ShouldBeTrue();
        service.IsHolding.ShouldBeTrue();
    }

    [Fact]
    public async Task TryAcquireAsync_WhenSemaphoreFull_ShouldFail()
    {
        // Arrange
        const int maxCount = 2;
        service = CreateService("test-semaphore", maxCount);
        var emptyMetadata = new Dictionary<string, string>();

        // Fill the semaphore with other holders
        await provider.TryAcquireAsync("test-semaphore", "other-1", maxCount, emptyMetadata, TimeSpan.FromMinutes(5));
        await provider.TryAcquireAsync("test-semaphore", "other-2", maxCount, emptyMetadata, TimeSpan.FromMinutes(5));

        // Act
        bool acquired = await service.TryAcquireAsync();

        // Assert
        acquired.ShouldBeFalse();
        service.IsHolding.ShouldBeFalse();
    }

    [Fact]
    public async Task ReleaseAsync_ShouldReleaseSlot()
    {
        // Arrange
        service = CreateService("test-semaphore", 3);
        await service.TryAcquireAsync();
        service.IsHolding.ShouldBeTrue();

        // Act
        await service.ReleaseAsync();

        // Assert
        service.IsHolding.ShouldBeFalse();
    }

    [Fact]
    public async Task CurrentStatus_ShouldReflectHoldingState()
    {
        // Arrange
        service = CreateService("test-semaphore", 3);

        // Act & Assert - before acquiring
        service.CurrentStatus.IsHolding.ShouldBeFalse();

        await service.TryAcquireAsync();

        // After acquiring
        service.CurrentStatus.IsHolding.ShouldBeTrue();
        service.CurrentStatus.CurrentCount.ShouldBe(1);
    }

    [Fact]
    public void HolderId_ShouldBeSetFromOptions()
    {
        // Arrange
        const string expectedHolderId = "custom-holder-id";
        var options = new SemaphoreOptions
        {
            SemaphoreName = "test-semaphore",
            MaxCount = 3,
            HolderId = expectedHolderId,
            AutoStart = false
        };
        service = new SemaphoreService(provider, Options.Create(options), loggerFactory.CreateLogger<SemaphoreService>());

        // Assert
        service.HolderId.ShouldBe(expectedHolderId);
    }

    [Fact]
    public void SemaphoreName_ShouldBeSetFromOptions()
    {
        // Arrange
        const string expectedName = "my-semaphore";
        service = CreateService(expectedName, 3);

        // Assert
        service.SemaphoreName.ShouldBe(expectedName);
    }

    [Fact]
    public void MaxCount_ShouldBeSetFromOptions()
    {
        // Arrange
        const int expectedMaxCount = 5;
        service = CreateService("test-semaphore", expectedMaxCount);

        // Assert
        service.MaxCount.ShouldBe(expectedMaxCount);
    }

    [Fact]
    public async Task GetStatusChangesAsync_ShouldEmitEventsOnAcquire()
    {
        // Arrange
        service = CreateService("test-semaphore", 3);
        var events = new List<SemaphoreChangedEventArgs>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // Obtain the enumerator and advance it once. GetStatusChangesAsyncCoreImpl
        // registers the subscriber channel synchronously (before its first await),
        // so by the time MoveNextAsync() suspends the subscription is already in place.
        // No Task.Delay is needed to coordinate ordering.
        IAsyncEnumerator<SemaphoreChangedEventArgs> enumerator =
            service.GetStatusChangesAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        ValueTask<bool> pendingMove = enumerator.MoveNextAsync();

        // Act - subscription is registered; events produced here will be delivered.
        await service.TryAcquireAsync();

        // Drain events until we observe the holding transition.
        try
        {
            while (await pendingMove)
            {
                events.Add(enumerator.Current);
                if (enumerator.Current.CurrentStatus.IsHolding)
                    break;
                pendingMove = enumerator.MoveNextAsync();
            }
        }
        finally
        {
            await enumerator.DisposeAsync();
        }

        // Assert
        events.ShouldNotBeEmpty();
        events.ShouldContain(e => e.CurrentStatus.IsHolding);
    }

    [Fact]
    public async Task WaitForSlotAsync_WithAutoStartTrue_WhenAlreadyHolding_ShouldReturnImmediately()
    {
        // With AutoStart = true the slot belongs to the service, so a wait completes while the
        // service holds it. (With AutoStart = false a wait does not complete while another caller
        // owns the slot; see WaitForSlotAsync_WithAutoStartFalse_WhileAnotherCallerHoldsTheSlot_WaitsUntilRelease.)
        var options = new SemaphoreOptions
        {
            SemaphoreName = "test-semaphore",
            MaxCount = 3,
            AutoStart = true,
            HeartbeatTimeout = TimeSpan.FromMinutes(5)
        };
        service = new SemaphoreService(provider, Options.Create(options), loggerFactory.CreateLogger<SemaphoreService>());
        await service.StartAsync();
        service.IsHolding.ShouldBeTrue();

        await service.WaitForSlotAsync().WaitAsync(TimeSpan.FromSeconds(5));
        service.IsHolding.ShouldBeTrue();
    }

    [Fact]
    public async Task WaitForSlotAsync_WithTimeout_WhenSlotAcquired_ShouldReturnTrue()
    {
        service = CreateService("test-semaphore", 3);

        // The wait acquires the slot itself and becomes its owner.
        bool result = await service.WaitForSlotAsync(TimeSpan.FromSeconds(5));

        result.ShouldBeTrue();
        service.IsHolding.ShouldBeTrue();

        // The slot belongs to the caller that waited, so another caller does not get it.
        (await service.TryAcquireAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task WaitForSlotAsync_WithTimeout_WhenTimeoutExpires_ShouldReturnFalse()
    {
        // Fill the semaphore so no slot is available
        const int maxCount = 1;
        service = CreateService("test-semaphore", maxCount);
        var emptyMeta = new Dictionary<string, string>();
        await provider.TryAcquireAsync("test-semaphore", "other", maxCount, emptyMeta, TimeSpan.FromMinutes(5));

        // Try with a very short timeout — should return false
        bool result = await service.WaitForSlotAsync(TimeSpan.FromMilliseconds(50));
        result.ShouldBeFalse();
    }

    [Fact]
    public async Task GetSemaphoreInfoAsync_ShouldReturnCurrentInfo()
    {
        service = CreateService("test-semaphore", 5);
        await service.TryAcquireAsync();

        SemaphoreInfo? info = await service.GetSemaphoreInfoAsync();

        info.ShouldNotBeNull();
        info.SemaphoreName.ShouldBe("test-semaphore");
        info.MaxCount.ShouldBe(5);
        info.CurrentCount.ShouldBeGreaterThanOrEqualTo(1);
        info.Holders.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task StopAsync_WhenHolding_ShouldRelease()
    {
        service = CreateService("test-semaphore", 3);
        await service.TryAcquireAsync();
        service.IsHolding.ShouldBeTrue();

        await service.StopAsync();

        service.IsHolding.ShouldBeFalse();
    }

    [Fact]
    public async Task StopAsync_WhenNotHolding_ShouldNotThrow()
    {
        service = CreateService("test-semaphore", 3);
        await Should.NotThrowAsync(() => service.StopAsync());
    }

    [Fact]
    public async Task StartAsync_WithAutoStartFalse_ShouldNotAcquireSlot()
    {
        service = CreateService("test-semaphore", 3);
        await service.StartAsync();
        service.IsHolding.ShouldBeFalse();
    }

    [Fact]
    public async Task StartAsync_WithAutoStartTrue_ShouldAcquireSlot()
    {
        var options = new SemaphoreOptions
        {
            SemaphoreName = "test-semaphore",
            MaxCount = 3,
            AutoStart = true,
            HeartbeatInterval = TimeSpan.FromSeconds(10),
            HeartbeatTimeout = TimeSpan.FromSeconds(30),
            AcquisitionInterval = TimeSpan.FromSeconds(5)
        };
        service = new SemaphoreService(provider, Options.Create(options), loggerFactory.CreateLogger<SemaphoreService>());
        await service.StartAsync();
        service.IsHolding.ShouldBeTrue();
    }

    [Fact]
    public async Task DisposeAsync_ShouldNotThrow()
    {
        service = CreateService("test-semaphore", 3);
        await Should.NotThrowAsync(() => service.DisposeAsync().AsTask());
        service = null; // prevent double-dispose in teardown
    }

    [Fact]
    public async Task DisposeAsync_CalledMultipleTimes_ShouldNotThrow()
    {
        service = CreateService("test-semaphore", 3);
        await service.DisposeAsync();
        await Should.NotThrowAsync(() => service.DisposeAsync().AsTask());
        service = null;
    }

    [Fact]
    public void Dispose_ShouldNotThrow()
    {
        service = CreateService("test-semaphore", 3);
        Should.NotThrow(() => service.Dispose());
        service = null;
    }

    [Fact]
    public async Task PublicMethods_AfterDispose_ShouldThrowObjectDisposedException()
    {
        service = CreateService("test-semaphore", 3);
        await service.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.TryAcquireAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.ReleaseAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.WaitForSlotAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.WaitForSlotAsync(TimeSpan.FromSeconds(1)));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.GetSemaphoreInfoAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.StartAsync());
        service = null;
    }

    [Fact]
    public async Task WaitForSlotAsync_WhenServiceDisposedWhileWaiting_ShouldThrowObjectDisposedException()
    {
        // Fill the semaphore so WaitForSlotAsync must block waiting for a slot.
        const int maxCount = 1;
        service = CreateService("test-semaphore", maxCount);
        var emptyMeta = new Dictionary<string, string>();
        await provider.TryAcquireAsync("test-semaphore", "other", maxCount, emptyMeta, TimeSpan.FromMinutes(5));

        Task waitTask = service.WaitForSlotAsync();

        // Dispose while WaitForSlotAsync is blocking — it should unblock and throw.
        await service.DisposeAsync();
        service = null;

        await Assert.ThrowsAsync<ObjectDisposedException>(() => waitTask);
    }

    [Fact]
    public async Task ReleaseAsync_WhenNotHolding_ShouldBeNoOp()
    {
        service = CreateService("test-semaphore", 3);
        // Should not throw; IsHolding stays false
        await service.ReleaseAsync();
        service.IsHolding.ShouldBeFalse();
    }

    [Fact]
    public async Task AcquireScopeAsync_WhenSlotAvailable_ReturnsScopeAndReleasesOnDispose()
    {
        // Arrange
        service = CreateService("test-semaphore", 1);

        // Act
        SemaphoreAcquisition? scope = await service.AcquireScopeAsync();

        // Assert: the scope reflects a held slot.
        scope.ShouldNotBeNull();
        scope!.HolderId.ShouldBe(service.HolderId);
        service.IsHolding.ShouldBeTrue();
        (await provider.GetCurrentCountAsync("test-semaphore", TimeSpan.FromSeconds(30))).ShouldBe(1);

        // Disposing the scope releases through the service.
        await scope.DisposeAsync();

        service.IsHolding.ShouldBeFalse();
        (await provider.GetCurrentCountAsync("test-semaphore", TimeSpan.FromSeconds(30))).ShouldBe(0);
    }

    [Fact]
    public async Task AcquireScopeAsync_WhenSemaphoreFull_ReturnsNull()
    {
        // Arrange
        const int maxCount = 1;
        service = CreateService("test-semaphore", maxCount);
        await provider.TryAcquireAsync("test-semaphore", "other-1", maxCount, new Dictionary<string, string>(), TimeSpan.FromMinutes(5));

        // Act
        SemaphoreAcquisition? scope = await service.AcquireScopeAsync();

        // Assert
        scope.ShouldBeNull();
        service.IsHolding.ShouldBeFalse();
    }

    [Fact]
    public async Task StopAsync_ShouldCompleteActiveStatusEnumerations()
    {
        // A GetStatusChangesAsync consumer blocks on its own subscriber channel; StopAsync must
        // complete it so the enumeration ends rather than hanging until disposal.
        service = CreateService("stop-semaphore", 1);
        var subscriberRegistered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task enumerationTask = Task.Run(async () =>
        {
            await foreach (SemaphoreChangedEventArgs _ in service.GetStatusChangesAsyncCore(CancellationToken.None, subscriberRegistered))
            {
                // drain
            }
        });

        // Wait until the enumerator has registered its subscriber channel, so that StopAsync
        // completes an active enumeration (a fixed delay is not enough on a loaded machine).
        await subscriberRegistered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync();

        // Completes promptly once StopAsync completes the subscriber channel.
        await enumerationTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task GetStatusChangesAsync_AfterStopAsync_ShouldCompleteImmediately()
    {
        // No event is broadcast after StopAsync, so an enumeration that starts after it must end
        // at once instead of waiting forever.
        service = CreateService("stop-semaphore-late", 1);
        await service.StopAsync();

        Task enumerationTask = Task.Run(async () =>
        {
            await foreach (SemaphoreChangedEventArgs _ in service.GetStatusChangesAsync())
            {
                // drain
            }
        });

        await enumerationTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task StopAsync_ShouldUnblockWaitForSlotWaiter()
    {
        // Occupy the only slot so the (manual) service cannot acquire and WaitForSlotAsync blocks.
        service = CreateService("stop-semaphore-2", 1);
        await provider.TryAcquireAsync("stop-semaphore-2", "other-holder", 1, new Dictionary<string, string>(), TimeSpan.FromMinutes(5));

        Task waitTask = service.WaitForSlotAsync();
        await Task.Delay(100);

        await service.StopAsync();

        // The waiter is released (the channel completes without an acquisition) and surfaces a stop
        // rather than hanging indefinitely.
        await Should.ThrowAsync<ObjectDisposedException>(() => waitTask.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task WaitForSlotAsync_AfterStopAsync_ShouldThrowWithoutStartingAcquisition()
    {
        // A stopped service must not start acquisition attempts for a new waiter. The waiter fails
        // at once, as a waiter does that StopAsync unblocks.
        service = CreateService("stop-semaphore-wait", 1);
        await service.StopAsync();

        await Should.ThrowAsync<ObjectDisposedException>(() => service.WaitForSlotAsync().WaitAsync(TimeSpan.FromSeconds(5)));

        service.LeaseLoop.IsRunning.ShouldBeFalse();
        service.IsHolding.ShouldBeFalse();
        (await provider.GetCurrentCountAsync("stop-semaphore-wait", TimeSpan.FromSeconds(30))).ShouldBe(0);
    }

    [Fact]
    public async Task WaitForSlotAsync_WithTimeout_AfterStopAsync_ShouldThrowWithoutStartingAcquisition()
    {
        service = CreateService("stop-semaphore-wait-timeout", 1);
        await service.StopAsync();

        await Should.ThrowAsync<ObjectDisposedException>(
            () => service.WaitForSlotAsync(TimeSpan.FromSeconds(30)).WaitAsync(TimeSpan.FromSeconds(5)));

        service.LeaseLoop.IsRunning.ShouldBeFalse();
        service.IsHolding.ShouldBeFalse();
        (await provider.GetCurrentCountAsync("stop-semaphore-wait-timeout", TimeSpan.FromSeconds(30))).ShouldBe(0);
    }

    [Fact]
    public async Task WaitForSlotAsync_WithAutoStartTrue_AfterStopAsync_ShouldThrowWithoutAcquiringAgain()
    {
        // With AutoStart = true the service holds a slot until StopAsync releases it. A wait after
        // the stop must fail at once and must not make the service acquire again.
        var options = new SemaphoreOptions
        {
            SemaphoreName = "stop-semaphore-wait-autostart",
            MaxCount = 1,
            AutoStart = true,
            HeartbeatTimeout = TimeSpan.FromMinutes(5)
        };
        service = new SemaphoreService(provider, Options.Create(options), loggerFactory.CreateLogger<SemaphoreService>());
        await service.StartAsync();
        service.IsHolding.ShouldBeTrue();

        await service.StopAsync();

        await Should.ThrowAsync<ObjectDisposedException>(() => service.WaitForSlotAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        await Should.ThrowAsync<ObjectDisposedException>(
            () => service.WaitForSlotAsync(TimeSpan.FromSeconds(30)).WaitAsync(TimeSpan.FromSeconds(5)));

        service.LeaseLoop.IsRunning.ShouldBeFalse();
        service.IsHolding.ShouldBeFalse();
        (await provider.GetCurrentCountAsync("stop-semaphore-wait-autostart", TimeSpan.FromSeconds(30))).ShouldBe(0);
    }

    [Fact]
    public async Task WaitForSlotAsync_WhenSlotBecomesAvailable_ReturnsOnceAcquired()
    {
        // Arrange: another holder has the only slot, so the wait cannot complete yet.
        const string semaphore = "test-semaphore";
        await provider.TryAcquireAsync(semaphore, "other-holder", 1, new Dictionary<string, string>(), TimeSpan.FromMinutes(5));
        service = CreateManualService(semaphore);
        Task waitTask = service.WaitForSlotAsync();

        // Act: the slot becomes free.
        await provider.ReleaseAsync(semaphore, "other-holder");

        // Assert: the wait completes promptly rather than blocking forever.
        await waitTask.WaitAsync(TimeSpan.FromSeconds(5));
        service.IsHolding.ShouldBeTrue();
    }

    [Fact]
    public async Task TryAcquireAsync_WhenProviderThrowsTransiently_RetriesThenSucceeds()
    {
        // Arrange: provider fails twice then succeeds, exercising the retry + backoff path.
        var mockProvider = new Mock<ISemaphoreProvider>();
        mockProvider.SetupSequence(p => p.TryAcquireAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("transient-1"))
            .ThrowsAsync(new InvalidOperationException("transient-2"))
            .ReturnsAsync(true);
        mockProvider.Setup(p => p.GetCurrentCountAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);

        await using var svc = new SemaphoreService(
            mockProvider.Object,
            Options.Create(new SemaphoreOptions
            {
                SemaphoreName = "retry-semaphore",
                MaxCount = 1,
                AutoStart = false,
                MaxRetryAttempts = 3,
                RetryBaseDelay = TimeSpan.FromMilliseconds(1),
                RetryMaxDelay = TimeSpan.FromMilliseconds(10),
                EnableDetailedLogging = true
            }),
            NullLogger<SemaphoreService>.Instance);

        // Act
        bool acquired = await svc.TryAcquireAsync();

        // Assert: succeeded on the third attempt.
        acquired.ShouldBeTrue();
        mockProvider.Verify(p => p.TryAcquireAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
            It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            Times.Exactly(3));
    }

    [Fact]
    public async Task TryAcquireAsync_WhenProviderAlwaysThrows_RethrowsAfterExhaustingRetries()
    {
        // Arrange: provider always throws; the service should retry then surface the last exception.
        var mockProvider = new Mock<ISemaphoreProvider>();
        mockProvider.Setup(p => p.TryAcquireAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));

        await using var svc = new SemaphoreService(
            mockProvider.Object,
            Options.Create(new SemaphoreOptions
            {
                SemaphoreName = "retry-semaphore",
                MaxCount = 1,
                AutoStart = false,
                MaxRetryAttempts = 2,
                RetryBaseDelay = TimeSpan.FromMilliseconds(1),
                RetryMaxDelay = TimeSpan.FromMilliseconds(10)
            }),
            NullLogger<SemaphoreService>.Instance);

        // Act & Assert: the original exception propagates after MaxRetryAttempts + 1 tries.
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.TryAcquireAsync());
        mockProvider.Verify(p => p.TryAcquireAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
            It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            Times.Exactly(3));
    }

    [Fact]
    public async Task AutoStart_HeartbeatTimerFires_KeepsSlotHeld()
    {
        // Arrange: the slot expires after 250 ms without a heartbeat.
        var options = new SemaphoreOptions
        {
            SemaphoreName = "heartbeat-semaphore",
            MaxCount = 1,
            AutoStart = true,
            HeartbeatInterval = Tick,
            HeartbeatTimeout = TimeSpan.FromMilliseconds(250),
            AcquisitionInterval = Tick,
            EnableDetailedLogging = true
        };
        service = CreateFakeClockService(options);

        // Act: AutoStart acquires immediately, then the heartbeats renew the slot.
        await service.StartAsync();
        service.IsHolding.ShouldBeTrue();
        await clock.RunTicksAsync(service.LeaseLoop, Tick, ticks: 10);

        // Assert: 500 ms have passed, twice the slot timeout, and the slot is still held (renewals succeeded).
        service.IsHolding.ShouldBeTrue();
        (await clockProvider.GetCurrentCountAsync("heartbeat-semaphore", options.HeartbeatTimeout)).ShouldBe(1);
    }

    [Fact]
    public async Task AutoStart_WhenInitiallyFull_AcquisitionTimerAcquiresOnceSlotFrees()
    {
        // Arrange: occupy the only slot, then start an auto-starting service that must wait.
        const string semaphore = "acquisition-semaphore";
        var meta = new Dictionary<string, string>();
        await clockProvider.TryAcquireAsync(semaphore, "other-holder", 1, meta, TimeSpan.FromMinutes(5));

        var options = new SemaphoreOptions
        {
            SemaphoreName = semaphore,
            MaxCount = 1,
            AutoStart = true,
            HeartbeatInterval = Tick,
            // Providers expire every holder using the caller's slot timeout (HeartbeatTimeout), not
            // the timeout the holder acquired with. "other-holder" never heartbeats, so with a short
            // timeout here it would count as dead once that much time had passed since it acquired.
            // Keep it far longer than the ticks of this test.
            HeartbeatTimeout = TimeSpan.FromMinutes(5),
            AcquisitionInterval = Tick
        };
        service = CreateFakeClockService(options);

        // Act: the acquisition attempts keep failing while the semaphore is full.
        await service.StartAsync();
        await clock.RunTicksAsync(service.LeaseLoop, Tick, ticks: 3);
        service.IsHolding.ShouldBeFalse();

        // Free the slot; the next acquisition attempt picks it up.
        await clockProvider.ReleaseAsync(semaphore, "other-holder");

        // Assert
        await clock.AdvanceAndWaitForTickAsync(service.LeaseLoop, Tick);
        service.IsHolding.ShouldBeTrue();
    }

    [Fact]
    public async Task ReleaseAsync_WithAutoStartFalse_DoesNotAcquireSlotAgain()
    {
        // Arrange
        const string semaphore = "manual-release-semaphore";
        service = CreateFakeClockManualService(semaphore);
        (await service.TryAcquireAsync()).ShouldBeTrue();

        // Act: release, then let several acquisition intervals pass.
        await service.ReleaseAsync();
        service.LeaseLoop.IsRunning.ShouldBeFalse("no acquisition attempts should follow the release");
        clock.Advance(Tick * 6);

        // Assert: the service did not take the slot back, so another holder can acquire it.
        service.IsHolding.ShouldBeFalse();
        (await clockProvider.GetCurrentCountAsync(semaphore, TimeSpan.FromMinutes(5))).ShouldBe(0);
        (await clockProvider.TryAcquireAsync(semaphore, "other-holder", 1, new Dictionary<string, string>(), TimeSpan.FromMinutes(5)))
            .ShouldBeTrue();
    }

    [Fact]
    public async Task AcquireScopeAsync_WithAutoStartFalse_DoesNotAcquireSlotAgainAfterDispose()
    {
        // Arrange
        const string semaphore = "manual-scope-semaphore";
        service = CreateFakeClockManualService(semaphore);

        // Act
        await using (SemaphoreAcquisition? scope = await service.AcquireScopeAsync())
        {
            scope.ShouldNotBeNull();
        }

        service.LeaseLoop.IsRunning.ShouldBeFalse("no acquisition attempts should follow the release");
        clock.Advance(Tick * 6);

        // Assert
        service.IsHolding.ShouldBeFalse();
        (await clockProvider.GetCurrentCountAsync(semaphore, TimeSpan.FromMinutes(5))).ShouldBe(0);
    }

    [Fact]
    public async Task ReleaseAsync_WithAutoStartTrue_AcquiresSlotAgain()
    {
        // Arrange: AutoStart = true means "hold a slot while the service runs".
        var options = new SemaphoreOptions
        {
            SemaphoreName = "auto-release-semaphore",
            MaxCount = 1,
            AutoStart = true,
            HeartbeatTimeout = TimeSpan.FromMinutes(5),
            AcquisitionInterval = Tick
        };
        service = CreateFakeClockService(options);
        await service.StartAsync();
        service.IsHolding.ShouldBeTrue();

        // Act
        await service.ReleaseAsync();
        service.IsHolding.ShouldBeFalse();

        // Assert: the next acquisition attempt takes the slot again.
        await clock.AdvanceAndWaitForTickAsync(service.LeaseLoop, Tick);
        service.IsHolding.ShouldBeTrue();
    }

    [Fact]
    public async Task WaitForSlotAsync_WithAutoStartFalse_AcquiresFreeSlotWithoutOtherCalls()
    {
        // Arrange
        service = CreateManualService("manual-wait-free-semaphore");

        // Act: no TryAcquireAsync call. The wait itself must acquire the slot.
        await service.WaitForSlotAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        service.IsHolding.ShouldBeTrue();
    }

    [Fact]
    public async Task WaitForSlotAsync_WithAutoStartFalse_AcquiresSlotWhenItBecomesFree()
    {
        // Arrange: another holder has the only slot.
        const string semaphore = "manual-wait-full-semaphore";
        await clockProvider.TryAcquireAsync(semaphore, "other-holder", 1, new Dictionary<string, string>(), TimeSpan.FromMinutes(5));
        service = CreateFakeClockManualService(semaphore);

        // The wait starts an immediate acquisition attempt, which fails, and then one attempt per interval.
        Task<bool> waitTask = service.WaitForSlotAsync(TimeSpan.FromSeconds(10));
        await service.LeaseLoop.WaitForTicksAsync(1).WaitAsync(TestHelpers.FakeClockWaitTimeout);
        await clock.RunTicksAsync(service.LeaseLoop, Tick, ticks: 2);
        waitTask.IsCompleted.ShouldBeFalse();

        // Act
        await clockProvider.ReleaseAsync(semaphore, "other-holder");
        await clock.AdvanceAndWaitForTickAsync(service.LeaseLoop, Tick);

        // Assert
        (await waitTask.WaitAsync(TestHelpers.FakeClockWaitTimeout)).ShouldBeTrue();
        service.IsHolding.ShouldBeTrue();
    }

    [Fact]
    public async Task WaitForSlotAsync_WithAutoStartFalse_AfterReleaseOfOwnSlot_AcquiresAgain()
    {
        // Arrange: a waiter is active while the service releases its own slot.
        service = CreateManualService("manual-wait-release-semaphore");
        (await service.TryAcquireAsync()).ShouldBeTrue();
        await service.ReleaseAsync();

        // Act
        bool acquired = await service.WaitForSlotAsync(TimeSpan.FromSeconds(5));

        // Assert
        acquired.ShouldBeTrue();
        service.IsHolding.ShouldBeTrue();
    }

    [Fact]
    public async Task WaitForSlotAsync_WithAutoStartFalse_AfterTimeout_StopsAcquiring()
    {
        // Arrange: another holder has the only slot, so the wait times out.
        const string semaphore = "manual-wait-timeout-semaphore";
        await clockProvider.TryAcquireAsync(semaphore, "other-holder", 1, new Dictionary<string, string>(), TimeSpan.FromMinutes(5));
        service = CreateFakeClockManualService(semaphore);

        TimeSpan waitTimeout = TimeSpan.FromMilliseconds(200);
        Task<bool> wait = service.WaitForSlotAsync(waitTimeout);

        // The immediate acquisition attempt creates the timer for the next attempt. Wait for it, so that the
        // clock moves only once that timer exists.
        await service.LeaseLoop.WaitForTicksAsync(1).WaitAsync(TestHelpers.FakeClockWaitTimeout);
        clock.Advance(waitTimeout);
        (await wait.WaitAsync(TestHelpers.FakeClockWaitTimeout)).ShouldBeFalse();

        // Act: the slot becomes free after the waiter has left.
        await clockProvider.ReleaseAsync(semaphore, "other-holder");

        // The next acquisition attempt sees that no caller waits and ends the attempts without acquiring.
        clock.Advance(Tick);
        await TestHelpers.WaitForConditionAsync(
            () => !service.LeaseLoop.IsRunning, TestHelpers.FakeClockWaitTimeout, CancellationToken.None);

        // Assert: no caller waits for the slot, so the service must not acquire it.
        service.IsHolding.ShouldBeFalse();
        (await clockProvider.GetCurrentCountAsync(semaphore, TimeSpan.FromMinutes(5))).ShouldBe(0);
    }

    [Fact]
    public async Task HeartbeatLost_WithAutoStartFalse_DoesNotAcquireSlotAgain()
    {
        const string semaphore = "manual-heartbeat-lost-semaphore";
        var options = new SemaphoreOptions
        {
            SemaphoreName = semaphore,
            MaxCount = 1,
            AutoStart = false,
            HeartbeatInterval = Tick,
            HeartbeatTimeout = TimeSpan.FromMinutes(5),
            AcquisitionInterval = Tick
        };
        service = CreateFakeClockService(options);
        (await service.TryAcquireAsync()).ShouldBeTrue();

        // Act: the slot is removed in the store, so the next heartbeat fails.
        await clockProvider.ReleaseAsync(semaphore, service.HolderId);
        await clock.AdvanceAndWaitForTickAsync(service.LeaseLoop, Tick);
        service.IsHolding.ShouldBeFalse();
        service.LeaseLoop.IsRunning.ShouldBeFalse("no acquisition attempts should follow the loss");
        clock.Advance(Tick * 6);

        // Assert
        service.IsHolding.ShouldBeFalse();
        service.CurrentStatus.NextAcquisitionAttempt.ShouldBeNull();
        (await clockProvider.GetCurrentCountAsync(semaphore, TimeSpan.FromMinutes(5))).ShouldBe(0);
    }

    [Fact]
    public async Task HeartbeatLost_WithAutoStartTrue_AcquiresSlotAgainWhenItBecomesFree()
    {
        const string semaphore = "auto-heartbeat-lost-semaphore";
        var emptyMetadata = new Dictionary<string, string>();
        var options = new SemaphoreOptions
        {
            SemaphoreName = semaphore,
            MaxCount = 1,
            AutoStart = true,
            HeartbeatInterval = Tick,
            HeartbeatTimeout = TimeSpan.FromMinutes(5),
            AcquisitionInterval = Tick
        };
        service = CreateFakeClockService(options);
        await service.StartAsync();
        service.IsHolding.ShouldBeTrue();

        // Act: another holder takes the slot in the store, so the next heartbeat fails.
        await clockProvider.ReleaseAsync(semaphore, service.HolderId);
        (await clockProvider.TryAcquireAsync(semaphore, "other", 1, emptyMetadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        await clock.AdvanceAndWaitForTickAsync(service.LeaseLoop, Tick);
        service.IsHolding.ShouldBeFalse();

        // Assert: the service schedules a new attempt, and takes the slot when it is free again.
        service.CurrentStatus.NextAcquisitionAttempt.ShouldBe(clock.GetUtcNow() + Tick);
        await clockProvider.ReleaseAsync(semaphore, "other");
        await clock.AdvanceAndWaitForTickAsync(service.LeaseLoop, Tick);
        service.IsHolding.ShouldBeTrue();
    }

    [Fact]
    public async Task WaitForSlotAsync_WhileProviderCallIsInProgress_ReturnsOnTimeoutAndOnCancellation()
    {
        // Arrange: the provider never answers, so an acquire call holds the state lock of the service.
        var mockProvider = new Mock<ISemaphoreProvider>();
        mockProvider.Setup(p => p.TryAcquireAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, string _, int _, IReadOnlyDictionary<string, string> _, TimeSpan _, CancellationToken ct) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return false;
            });

        // The service runs on the fake clock, so the timeouts and cancellations below happen when the test
        // moves the clock. The mock provider keeps no time.
        var options = new SemaphoreOptions { SemaphoreName = "blocked-provider-semaphore", MaxCount = 1, AutoStart = false };
        await using var blockedService = new SemaphoreService(
            mockProvider.Object, Options.Create(options), loggerFactory.CreateLogger<SemaphoreService>(), clock);

        using var acquireCts = new CancellationTokenSource();
        Task<bool> blockedAcquire = blockedService.TryAcquireAsync(acquireCts.Token);

        // If a wait does not return while the provider call is in progress, it never returns. The
        // bound on each wait makes the test fail in that case. The bound is long, because the time
        // that a wait takes on a busy machine is not what this test is about.
        TimeSpan hangLimit = TimeSpan.FromSeconds(30);

        TimeSpan waitTimeout = TimeSpan.FromMilliseconds(50);
        for (int i = 0; i < 20; i++)
        {
            // Act and assert: the timeout gives false.
            Task<bool> timedWait = blockedService.WaitForSlotAsync(waitTimeout);
            clock.Advance(waitTimeout);
            (await timedWait.WaitAsync(hangLimit)).ShouldBeFalse();

            // Act and assert: cancellation gives OperationCanceledException. A hang gives
            // TimeoutException from the bound, which is not an OperationCanceledException.
            using var waitCts = new CancellationTokenSource(waitTimeout, clock);
            Task cancelledWait = blockedService.WaitForSlotAsync(waitCts.Token);
            clock.Advance(waitTimeout);
            await Should.ThrowAsync<OperationCanceledException>(() => cancelledWait.WaitAsync(hangLimit));
        }

        await acquireCts.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => blockedAcquire);
    }

    [Fact]
    public async Task AcquireScopeAsync_WithAutoStartFalse_SecondCallerGetsNullWhileFirstHoldsTheSlot()
    {
        // Arrange
        const string semaphore = "caller-second-scope-semaphore";
        service = CreateManualService(semaphore);

        // Act
        SemaphoreAcquisition? first = await service.AcquireScopeAsync();
        SemaphoreAcquisition? second = await service.AcquireScopeAsync();
        bool third = await service.TryAcquireAsync();

        // Assert: only the first caller owns the slot.
        first.ShouldNotBeNull();
        second.ShouldBeNull();
        third.ShouldBeFalse();
        service.IsHolding.ShouldBeTrue();
        (await provider.GetCurrentCountAsync(semaphore, TimeSpan.FromMinutes(5))).ShouldBe(1);

        await first.DisposeAsync();
        service.IsHolding.ShouldBeFalse();
        (await provider.GetCurrentCountAsync(semaphore, TimeSpan.FromMinutes(5))).ShouldBe(0);
    }

    [Fact]
    public async Task AcquireScopeAsync_WithAutoStartFalse_ConcurrentCallers_OnlyOneGetsAScope()
    {
        service = CreateManualService("caller-concurrent-scope-semaphore");

        for (int round = 0; round < 25; round++)
        {
            // Arrange: all callers start together.
            using var start = new ManualResetEventSlim(false);
            Task<SemaphoreAcquisition?>[] callers = Enumerable.Range(0, 20)
                .Select(_ => Task.Run(async () =>
                {
                    start.Wait();
                    return await service.AcquireScopeAsync();
                }))
                .ToArray();

            // Act
            start.Set();
            SemaphoreAcquisition?[] scopes = await Task.WhenAll(callers).WaitAsync(TimeSpan.FromSeconds(30));

            // Assert
            scopes.Count(scope => scope is not null).ShouldBe(1);
            service.IsHolding.ShouldBeTrue();

            await scopes.Single(scope => scope is not null)!.DisposeAsync();
            service.IsHolding.ShouldBeFalse();
        }
    }

    [Fact]
    public async Task AcquireScopeAsync_WithAutoStartFalse_DisposeOfAnOldScopeDoesNotReleaseTheSlotOfTheNextCaller()
    {
        // Arrange: the first caller releases with ReleaseAsync and keeps its scope object.
        const string semaphore = "caller-old-scope-semaphore";
        service = CreateManualService(semaphore);
        SemaphoreAcquisition? first = await service.AcquireScopeAsync();
        first.ShouldNotBeNull();
        await service.ReleaseAsync();

        SemaphoreAcquisition? second = await service.AcquireScopeAsync();
        second.ShouldNotBeNull();

        // Act
        await first.DisposeAsync();

        // Assert: the second caller still holds the slot.
        service.IsHolding.ShouldBeTrue();
        (await provider.GetCurrentCountAsync(semaphore, TimeSpan.FromMinutes(5))).ShouldBe(1);
        (await service.AcquireScopeAsync()).ShouldBeNull();

        await second.DisposeAsync();
        service.IsHolding.ShouldBeFalse();
    }

    [Fact]
    public async Task AcquireScopeAsync_WithAutoStartFalse_DisposeTwice_ReleasesOnlyOnce()
    {
        // Arrange
        const string semaphore = "caller-double-dispose-semaphore";
        service = CreateManualService(semaphore);
        SemaphoreAcquisition? first = await service.AcquireScopeAsync();
        first.ShouldNotBeNull();
        await first.DisposeAsync();

        SemaphoreAcquisition? second = await service.AcquireScopeAsync();
        second.ShouldNotBeNull();

        // Act: the second dispose (async and sync) must not release the slot of the next caller.
        await first.DisposeAsync();
        // ReSharper disable once MethodHasAsyncOverload
        first.Dispose();

        // Assert
        service.IsHolding.ShouldBeTrue();
        (await provider.GetCurrentCountAsync(semaphore, TimeSpan.FromMinutes(5))).ShouldBe(1);
    }

    [Fact]
    public async Task WaitForSlotAsync_WithAutoStartFalse_WhileAnotherCallerHoldsTheSlot_WaitsUntilRelease()
    {
        // Arrange: the first caller owns the slot.
        service = CreateFakeClockManualService("caller-wait-semaphore");
        (await service.TryAcquireAsync()).ShouldBeTrue();

        // Act and assert: a short wait does not get the slot.
        TimeSpan shortWait = TimeSpan.FromMilliseconds(150);
        Task<bool> expiringWait = service.WaitForSlotAsync(shortWait);
        clock.Advance(shortWait);
        (await expiringWait.WaitAsync(TestHelpers.FakeClockWaitTimeout)).ShouldBeFalse();
        service.IsHolding.ShouldBeTrue();

        Task<bool> timedWait = service.WaitForSlotAsync(TimeSpan.FromSeconds(30));
        clock.Advance(shortWait);
        timedWait.IsCompleted.ShouldBeFalse();

        // Act: the first caller releases.
        await service.ReleaseAsync();

        // Assert: the waiter now owns the slot, and no other caller can take it.
        (await timedWait.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeTrue();
        service.IsHolding.ShouldBeTrue();
        (await service.TryAcquireAsync()).ShouldBeFalse();

        // The overload without a timeout has the same behaviour.
        Task untimedWait = service.WaitForSlotAsync();
        clock.Advance(shortWait);
        untimedWait.IsCompleted.ShouldBeFalse();

        await service.ReleaseAsync();
        await untimedWait.WaitAsync(TimeSpan.FromSeconds(10));
        service.IsHolding.ShouldBeTrue();
        (await service.AcquireScopeAsync()).ShouldBeNull();
    }

    [Fact]
    public async Task WaitForSlotAsync_WithAutoStartFalse_ManyWaiters_GetTheSlotOneAtATime()
    {
        // Arrange
        service = CreateManualService("caller-many-waiters-semaphore");
        const int callerCount = 8;
        int insideProtectedCode = 0;
        int maxInsideProtectedCode = 0;
        int completed = 0;

        // Act: each caller waits for the slot, does some work and releases.
        Task[] callers = Enumerable.Range(0, callerCount)
            .Select(_ => Task.Run(async () =>
            {
                await service.WaitForSlotAsync();
                int inside = Interlocked.Increment(ref insideProtectedCode);
                InterlockedMax(ref maxInsideProtectedCode, inside);
                await Task.Delay(10);
                Interlocked.Decrement(ref insideProtectedCode);
                Interlocked.Increment(ref completed);
                await service.ReleaseAsync();
            }))
            .ToArray();

        await Task.WhenAll(callers).WaitAsync(TimeSpan.FromSeconds(60));

        // Assert
        completed.ShouldBe(callerCount);
        maxInsideProtectedCode.ShouldBe(1);
        service.IsHolding.ShouldBeFalse();
    }

    [Fact]
    public async Task WaitForSlotAsync_WithAutoStartFalse_StartedWhileOwnerReleases_AlwaysCompletes()
    {
        service = CreateManualService("caller-release-race-semaphore");

        for (int round = 0; round < 50; round++)
        {
            // Arrange
            (await service.TryAcquireAsync()).ShouldBeTrue();

            // Act: the wait starts at the same time as the release of the owner.
            Task<bool> wait = Task.Run(() => service.WaitForSlotAsync(TimeSpan.FromSeconds(30)));
            Task release = Task.Run(() => service.ReleaseAsync());

            // Assert: the waiter gets the slot in each order of the two calls.
            await release.WaitAsync(TimeSpan.FromSeconds(10));
            (await wait.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeTrue();
            service.IsHolding.ShouldBeTrue();

            await service.ReleaseAsync();
            service.IsHolding.ShouldBeFalse();
        }
    }

    [Fact]
    public async Task ReleaseAsync_WithAutoStartFalse_AfterReleaseAnotherCallerCanAcquire()
    {
        // Arrange
        service = CreateManualService("caller-release-semaphore");
        (await service.TryAcquireAsync()).ShouldBeTrue();
        (await service.TryAcquireAsync()).ShouldBeFalse();

        // Act
        await service.ReleaseAsync();
        await service.ReleaseAsync(); // no slot is held: no-op

        // Assert
        service.IsHolding.ShouldBeFalse();
        (await service.TryAcquireAsync()).ShouldBeTrue();
    }

    [Fact]
    public async Task HeartbeatLost_WithAutoStartFalse_OldScopeDoesNotReleaseTheSlotOfTheNextCaller()
    {
        const string semaphore = "caller-lost-slot-semaphore";
        var options = new SemaphoreOptions
        {
            SemaphoreName = semaphore,
            MaxCount = 1,
            AutoStart = false,
            HeartbeatInterval = Tick,
            HeartbeatTimeout = TimeSpan.FromMinutes(5),
            AcquisitionInterval = Tick
        };
        service = CreateFakeClockService(options);

        SemaphoreAcquisition? first = await service.AcquireScopeAsync();
        first.ShouldNotBeNull();

        // The slot is removed in the store. The next heartbeat fails.
        await clockProvider.ReleaseAsync(semaphore, service.HolderId);
        await clock.AdvanceAndWaitForTickAsync(service.LeaseLoop, Tick);
        service.IsHolding.ShouldBeFalse();

        // Act: a new caller acquires the slot, then the first caller disposes its old scope.
        SemaphoreAcquisition? second = await service.AcquireScopeAsync();
        second.ShouldNotBeNull();
        await first.DisposeAsync();

        // Assert
        service.IsHolding.ShouldBeTrue();
        (await clockProvider.GetCurrentCountAsync(semaphore, TimeSpan.FromMinutes(5))).ShouldBe(1);
    }

    [Fact]
    public async Task TryAcquireAsync_WithAutoStartTrue_WhileServiceHoldsItsSlot_ReturnsTrueForEachCaller()
    {
        // Arrange: AutoStart = true means that the slot belongs to the service, not to a caller.
        var options = new SemaphoreOptions
        {
            SemaphoreName = "caller-autostart-semaphore",
            MaxCount = 1,
            AutoStart = true,
            HeartbeatTimeout = TimeSpan.FromMinutes(5)
        };
        service = new SemaphoreService(provider, Options.Create(options), loggerFactory.CreateLogger<SemaphoreService>());
        await service.StartAsync();
        service.IsHolding.ShouldBeTrue();

        // Act and assert
        (await service.TryAcquireAsync()).ShouldBeTrue();
        (await service.TryAcquireAsync()).ShouldBeTrue();
        (await service.WaitForSlotAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue();
        service.IsHolding.ShouldBeTrue();
    }

    [Fact]
    public async Task TryAcquireAsync_WithAutoStartFalse_WhenSlotIsHeldWithoutOwner_TakesItWithoutProviderCall()
    {
        // Arrange: the provider blocks in the acquire call until the test lets it continue.
        var acquireStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acquireResult = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int acquireCalls = 0;

        var mockProvider = new Mock<ISemaphoreProvider>();
        mockProvider.Setup(p => p.TryAcquireAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                Interlocked.Increment(ref acquireCalls);
                acquireStarted.TrySetResult();
                return acquireResult.Task;
            });
        mockProvider.Setup(p => p.GetCurrentCountAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
        mockProvider.Setup(p => p.UpdateHeartbeatAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var options = new SemaphoreOptions { SemaphoreName = "caller-no-owner-semaphore", MaxCount = 1, AutoStart = false };
        await using var manualService = new SemaphoreService(
            mockProvider.Object, Options.Create(options), loggerFactory.CreateLogger<SemaphoreService>());

        // A waiter starts a background acquisition and leaves while the provider call is in progress.
        using var waitCts = new CancellationTokenSource();
        Task wait = manualService.WaitForSlotAsync(waitCts.Token);
        await acquireStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await waitCts.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => wait.WaitAsync(TimeSpan.FromSeconds(10)));

        // The background acquisition succeeds after the waiter has left: the slot has no owner.
        acquireResult.SetResult(true);
        await WaitUntilAsync(() => manualService.IsHolding, TimeSpan.FromSeconds(10));

        // Act and assert: the next caller becomes the owner, and a second caller does not get the slot.
        (await manualService.TryAcquireAsync()).ShouldBeTrue();
        (await manualService.TryAcquireAsync()).ShouldBeFalse();
        manualService.IsHolding.ShouldBeTrue();
        acquireCalls.ShouldBe(1);

        // The owner can release the slot.
        await manualService.ReleaseAsync();
        manualService.IsHolding.ShouldBeFalse();
        mockProvider.Verify(p => p.ReleaseAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task WaitForSlotAsync_WithAutoStartTrue_WhenServiceAcquiresLater_CompletesForEachWaiter()
    {
        // Arrange: another holder has the only slot, so the service cannot acquire at the start.
        const string semaphore = "caller-autostart-wait-semaphore";
        await provider.TryAcquireAsync(semaphore, "other-holder", 1, new Dictionary<string, string>(), TimeSpan.FromMinutes(5));
        var options = new SemaphoreOptions
        {
            SemaphoreName = semaphore,
            MaxCount = 1,
            AutoStart = true,
            HeartbeatTimeout = TimeSpan.FromMinutes(5),
            AcquisitionInterval = TimeSpan.FromMilliseconds(50)
        };
        service = new SemaphoreService(provider, Options.Create(options), loggerFactory.CreateLogger<SemaphoreService>());
        await service.StartAsync();
        service.IsHolding.ShouldBeFalse();

        Task firstWait = service.WaitForSlotAsync();
        Task<bool> secondWait = service.WaitForSlotAsync(TimeSpan.FromSeconds(30));

        // Act: the slot becomes free and the service acquires it in the background.
        await provider.ReleaseAsync(semaphore, "other-holder");

        // Assert: the slot belongs to the service, so both waits complete.
        await firstWait.WaitAsync(TimeSpan.FromSeconds(10));
        (await secondWait.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeTrue();
        service.IsHolding.ShouldBeTrue();
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value)
        {
            if (Interlocked.CompareExchange(ref target, value, current) == current)
                return;
        }
    }

    private SemaphoreService CreateManualService(string semaphoreName) =>
        new(provider, Options.Create(new SemaphoreOptions
        {
            SemaphoreName = semaphoreName,
            MaxCount = 1,
            AutoStart = false,
            // Far longer than the test runs, so that a holder that never heartbeats does not expire.
            HeartbeatTimeout = TimeSpan.FromMinutes(5),
            AcquisitionInterval = TimeSpan.FromMilliseconds(50)
        }), loggerFactory.CreateLogger<SemaphoreService>());

    /// <summary>
    /// Creates a service on the fake clock, with <see cref="clockProvider"/> as its provider.
    /// </summary>
    private SemaphoreService CreateFakeClockService(SemaphoreOptions options) =>
        TestHelpers.CreateSemaphoreService(clockProvider, options, clock);

    /// <summary>
    /// The fake-clock counterpart of <see cref="CreateManualService"/>.
    /// </summary>
    private SemaphoreService CreateFakeClockManualService(string semaphoreName) =>
        CreateFakeClockService(new SemaphoreOptions
        {
            SemaphoreName = semaphoreName,
            MaxCount = 1,
            AutoStart = false,
            // Far longer than the ticks of the test, so that a holder that never heartbeats does not expire.
            HeartbeatTimeout = TimeSpan.FromMinutes(5),
            AcquisitionInterval = Tick
        });

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        while (!condition())
        {
            if (cts.IsCancellationRequested)
                throw new TimeoutException("Condition was not met within the allotted time.");
            await Task.Delay(20);
        }
    }

    private SemaphoreService CreateService(string semaphoreName, int maxCount) =>
        new(provider, Options.Create(new SemaphoreOptions
        {
            SemaphoreName = semaphoreName,
            MaxCount = maxCount,
            AutoStart = false
        }), loggerFactory.CreateLogger<SemaphoreService>());
}

