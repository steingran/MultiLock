using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MultiLock.InMemory;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

/// <summary>
/// Tests what the services do when the provider fails during a heartbeat or an acquisition attempt of the
/// lease loop, and when they are started twice. All tests run on a fake clock.
/// </summary>
public class LeaseErrorHandlingTests : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    private readonly FakeTimeProvider clock = new();
    private readonly InMemoryLeaderElectionProvider leaderBackend;
    private readonly InMemorySemaphoreProvider semaphoreBackend;

    public LeaseErrorHandlingTests()
    {
        leaderBackend = new InMemoryLeaderElectionProvider(NullLogger<InMemoryLeaderElectionProvider>.Instance, clock);
        semaphoreBackend = new InMemorySemaphoreProvider(NullLogger<InMemorySemaphoreProvider>.Instance, clock);
    }

    public void Dispose()
    {
        leaderBackend.Dispose();
        semaphoreBackend.Dispose();
    }

    /// <summary>
    /// An error, and a cancellation that comes from inside the provider and not from the loop. The services treat
    /// both as a failed call and try again on the next tick.
    /// </summary>
    public static TheoryData<string> ProviderFailures => ["error", "provider cancellation"];

    private static Exception CreateFailure(string kind) => kind == "error"
        ? new InvalidOperationException("The backend is not available")
        : new OperationCanceledException("The provider gave up");

    [Theory]
    [MemberData(nameof(ProviderFailures))]
    public async Task LeaderElection_WhenHeartbeatFails_StaysLeaderAndSendsTheNextHeartbeat(string failure)
    {
        // Arrange
        var provider = new FlakyLeaderElectionProvider(leaderBackend);
        var logger = new WarningLogger<LeaderElectionService>();
        await using LeaderElectionService service = CreateLeaderElectionService(provider, logger);
        await service.StartAsync();
        service.IsLeader.ShouldBeTrue();

        // Act: the next heartbeat fails.
        Exception exception = CreateFailure(failure);
        provider.HeartbeatFailure = exception;
        await clock.AdvanceAndWaitForTickAsync(service.LeaseLoop, Interval);

        // Assert: the service is still leader and keeps sending heartbeats.
        provider.HeartbeatCalls.ShouldBe(1);
        service.IsLeader.ShouldBeTrue();
        service.LeaseLoop.IsRunning.ShouldBeTrue();
        if (failure == "error")
            logger.Exceptions.ShouldBe([exception]);
        else
            logger.Exceptions.ShouldBeEmpty();

        provider.HeartbeatFailure = null;
        await clock.AdvanceAndWaitForTickAsync(service.LeaseLoop, Interval);
        provider.HeartbeatCalls.ShouldBe(2);
        (await leaderBackend.GetCurrentLeaderAsync("errors")).ShouldNotBeNull().LastHeartbeat.ShouldBe(clock.GetUtcNow());
    }

    [Fact]
    public async Task LeaderElection_StartAsyncTwice_StartsTheElectionOnce()
    {
        // Arrange
        var provider = new FlakyLeaderElectionProvider(leaderBackend);
        await using LeaderElectionService service = CreateLeaderElectionService(provider, new WarningLogger<LeaderElectionService>());

        // Act
        await service.StartAsync();
        await service.StartAsync();

        // Assert: the second call neither tries to acquire again nor restarts the heartbeats.
        provider.AcquireCalls.ShouldBe(1);
        service.IsLeader.ShouldBeTrue();
        await clock.AdvanceAndWaitForTickAsync(service.LeaseLoop, Interval);
        provider.HeartbeatCalls.ShouldBe(1);
    }

    [Theory]
    [MemberData(nameof(ProviderFailures))]
    public async Task Semaphore_WhenHeartbeatFails_KeepsTheSlotAndSendsTheNextHeartbeat(string failure)
    {
        // Arrange
        var provider = new FlakySemaphoreProvider(semaphoreBackend);
        var logger = new WarningLogger<SemaphoreService>();
        await using SemaphoreService service = CreateSemaphoreService(provider, logger);
        await service.StartAsync();
        service.IsHolding.ShouldBeTrue();

        // Act: the next heartbeat fails.
        Exception exception = CreateFailure(failure);
        provider.HeartbeatFailure = exception;
        await clock.AdvanceAndWaitForTickAsync(service.LeaseLoop, Interval);

        // Assert: the service still holds the slot and keeps sending heartbeats. The retry of provider calls
        // logs every failure that it gives up on, a cancellation inside the provider included.
        provider.HeartbeatCalls.ShouldBe(1);
        service.IsHolding.ShouldBeTrue();
        service.LeaseLoop.IsRunning.ShouldBeTrue();
        logger.Exceptions.ShouldNotBeEmpty();
        logger.Exceptions.ShouldAllBe(logged => ReferenceEquals(logged, exception));

        provider.HeartbeatFailure = null;
        await clock.AdvanceAndWaitForTickAsync(service.LeaseLoop, Interval);
        provider.HeartbeatCalls.ShouldBe(2);
        (await semaphoreBackend.GetHoldersAsync("errors")).ShouldHaveSingleItem().LastHeartbeat.ShouldBe(clock.GetUtcNow());
    }

    [Theory]
    [MemberData(nameof(ProviderFailures))]
    public async Task Semaphore_WhenBackgroundAcquisitionFails_TriesAgainOnTheNextTick(string failure)
    {
        // Arrange: another holder has the only slot, so the service starts to try in the background.
        var provider = new FlakySemaphoreProvider(semaphoreBackend);
        var logger = new WarningLogger<SemaphoreService>();
        await semaphoreBackend.TryAcquireAsync("errors", "other-holder", 1, new Dictionary<string, string>(), TimeSpan.FromMinutes(5));
        await using SemaphoreService service = CreateSemaphoreService(provider, logger);
        await service.StartAsync();
        service.IsHolding.ShouldBeFalse();

        // Act: the slot is free, but the next attempt fails.
        await semaphoreBackend.ReleaseAsync("errors", "other-holder");
        Exception exception = CreateFailure(failure);
        provider.AcquireFailure = exception;
        await clock.AdvanceAndWaitForTickAsync(service.LeaseLoop, Interval);

        // Assert: the failure ends neither the attempts nor the service, and it is logged.
        service.IsHolding.ShouldBeFalse();
        service.LeaseLoop.IsRunning.ShouldBeTrue();
        logger.Exceptions.ShouldNotBeEmpty();
        logger.Exceptions.ShouldAllBe(logged => ReferenceEquals(logged, exception));

        provider.AcquireFailure = null;
        await clock.AdvanceAndWaitForTickAsync(service.LeaseLoop, Interval);
        service.IsHolding.ShouldBeTrue();
    }

    [Fact]
    public async Task Semaphore_StartAsyncTwice_AcquiresOnce()
    {
        // Arrange
        var provider = new FlakySemaphoreProvider(semaphoreBackend);
        await using SemaphoreService service = CreateSemaphoreService(provider, new WarningLogger<SemaphoreService>());

        // Act
        await service.StartAsync();
        await service.StartAsync();

        // Assert: the second call neither acquires again nor restarts the heartbeats.
        provider.AcquireCalls.ShouldBe(1);
        service.IsHolding.ShouldBeTrue();
        await clock.AdvanceAndWaitForTickAsync(service.LeaseLoop, Interval);
        provider.HeartbeatCalls.ShouldBe(1);
    }

    private LeaderElectionService CreateLeaderElectionService(ILeaderElectionProvider provider, ILogger<LeaderElectionService> logger) =>
        new(provider,
            Options.Create(new LeaderElectionOptions
            {
                ElectionGroup = "errors",
                ParticipantId = "participant",
                HeartbeatInterval = Interval,
                ElectionInterval = Interval
            }),
            logger,
            clock);

    private SemaphoreService CreateSemaphoreService(ISemaphoreProvider provider, ILogger<SemaphoreService> logger) =>
        new(provider,
            Options.Create(new SemaphoreOptions
            {
                SemaphoreName = "errors",
                MaxCount = 1,
                HeartbeatInterval = Interval,
                HeartbeatTimeout = TimeSpan.FromMinutes(5),
                AcquisitionInterval = Interval,
                // One call per heartbeat or attempt, so that a failure reaches the lease loop at once.
                MaxRetryAttempts = 0
            }),
            logger,
            clock);

    /// <summary>
    /// Collects the exceptions of warnings and errors.
    /// </summary>
    private sealed class WarningLogger<T> : ILogger<T>
    {
        private readonly List<Exception> exceptions = [];

        public IReadOnlyList<Exception> Exceptions
        {
            get
            {
                lock (exceptions)
                    return exceptions.ToList();
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning && exception != null)
            {
                lock (exceptions)
                    exceptions.Add(exception);
            }
        }
    }

    /// <summary>
    /// Passes every call to the in-memory provider, counts acquisitions and heartbeats, and throws the given
    /// failure instead while one is set.
    /// </summary>
    private sealed class FlakyLeaderElectionProvider(ILeaderElectionProvider inner) : ILeaderElectionProvider
    {
        private int acquireCalls;
        private int heartbeatCalls;

        public Exception? HeartbeatFailure { get; set; }

        public int AcquireCalls => Volatile.Read(ref acquireCalls);

        public int HeartbeatCalls => Volatile.Read(ref heartbeatCalls);

        public Task<bool> TryAcquireLeadershipAsync(
            string electionGroup,
            string participantId,
            IReadOnlyDictionary<string, string> metadata,
            TimeSpan lockTimeout,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref acquireCalls);
            return inner.TryAcquireLeadershipAsync(electionGroup, participantId, metadata, lockTimeout, cancellationToken);
        }

        public Task<bool> UpdateHeartbeatAsync(
            string electionGroup,
            string participantId,
            IReadOnlyDictionary<string, string> metadata,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref heartbeatCalls);
            return HeartbeatFailure is { } failure
                ? Task.FromException<bool>(failure)
                : inner.UpdateHeartbeatAsync(electionGroup, participantId, metadata, cancellationToken);
        }

        public Task ReleaseLeadershipAsync(string electionGroup, string participantId, CancellationToken cancellationToken = default)
            => inner.ReleaseLeadershipAsync(electionGroup, participantId, cancellationToken);

        public Task<LeaderInfo?> GetCurrentLeaderAsync(string electionGroup, CancellationToken cancellationToken = default)
            => inner.GetCurrentLeaderAsync(electionGroup, cancellationToken);

        public Task<bool> IsLeaderAsync(string electionGroup, string participantId, CancellationToken cancellationToken = default)
            => inner.IsLeaderAsync(electionGroup, participantId, cancellationToken);

        public Task<bool> HealthCheckAsync(CancellationToken cancellationToken = default)
            => inner.HealthCheckAsync(cancellationToken);

        // The test class owns the in-memory provider and disposes it.
        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Passes every call to the in-memory provider, counts acquisitions and heartbeats, and throws the given
    /// failure instead while one is set.
    /// </summary>
    private sealed class FlakySemaphoreProvider(ISemaphoreProvider inner) : ISemaphoreProvider
    {
        private int acquireCalls;
        private int heartbeatCalls;

        public Exception? AcquireFailure { get; set; }

        public Exception? HeartbeatFailure { get; set; }

        public int AcquireCalls => Volatile.Read(ref acquireCalls);

        public int HeartbeatCalls => Volatile.Read(ref heartbeatCalls);

        public Task<bool> TryAcquireAsync(
            string semaphoreName,
            string holderId,
            int maxCount,
            IReadOnlyDictionary<string, string> metadata,
            TimeSpan slotTimeout,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref acquireCalls);
            return AcquireFailure is { } failure
                ? Task.FromException<bool>(failure)
                : inner.TryAcquireAsync(semaphoreName, holderId, maxCount, metadata, slotTimeout, cancellationToken);
        }

        public Task<bool> UpdateHeartbeatAsync(
            string semaphoreName,
            string holderId,
            IReadOnlyDictionary<string, string> metadata,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref heartbeatCalls);
            return HeartbeatFailure is { } failure
                ? Task.FromException<bool>(failure)
                : inner.UpdateHeartbeatAsync(semaphoreName, holderId, metadata, cancellationToken);
        }

        public Task ReleaseAsync(string semaphoreName, string holderId, CancellationToken cancellationToken = default)
            => inner.ReleaseAsync(semaphoreName, holderId, cancellationToken);

        public Task<int> GetCurrentCountAsync(string semaphoreName, TimeSpan slotTimeout, CancellationToken cancellationToken = default)
            => inner.GetCurrentCountAsync(semaphoreName, slotTimeout, cancellationToken);

        public Task<IReadOnlyList<SemaphoreHolder>> GetHoldersAsync(string semaphoreName, CancellationToken cancellationToken = default)
            => inner.GetHoldersAsync(semaphoreName, cancellationToken);

        public Task<bool> IsHoldingAsync(string semaphoreName, string holderId, CancellationToken cancellationToken = default)
            => inner.IsHoldingAsync(semaphoreName, holderId, cancellationToken);

        public Task<bool> HealthCheckAsync(CancellationToken cancellationToken = default)
            => inner.HealthCheckAsync(cancellationToken);

        // The test class owns the in-memory provider and disposes it.
        public void Dispose()
        {
        }
    }
}
