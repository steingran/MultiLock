using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MultiLock.FileSystem;
using MultiLock.InMemory;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

/// <summary>
/// Tests for registering more than one leader election in the same application (keyed elections).
/// </summary>
public class KeyedLeaderElectionTests
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    // The heartbeat and election interval of FastTimings.
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(100);

    // The tests that hand leadership from one instance to another run on this fake clock, so that they
    // control each election tick instead of waiting for real time to pass.
    private readonly FakeTimeProvider clock = new();

    [Fact]
    public async Task TwoKeyedElections_ShouldEachElectALeader()
    {
        // Arrange
        using IHost host = BuildHost(services =>
        {
            services.AddKeyedInMemoryLeaderElection("scheduler", FastTimings);
            services.AddKeyedInMemoryLeaderElection("cleanup", FastTimings);
        });

        ILeaderElectionService scheduler = host.Services.GetRequiredKeyedService<ILeaderElectionService>("scheduler");
        ILeaderElectionService cleanup = host.Services.GetRequiredKeyedService<ILeaderElectionService>("cleanup");

        // Act
        await host.StartAsync();

        // Assert
        scheduler.ShouldNotBeSameAs(cleanup);
        await TestHelpers.WaitForConditionAsync(() => scheduler.IsLeader && cleanup.IsLeader, WaitTimeout, CancellationToken.None);

        await host.StopAsync();
    }

    [Fact]
    public async Task TwoKeyedElections_OnSharedBackend_ShouldElectIndependently()
    {
        // Arrange: two application instances, each with a "scheduler" and a "cleanup" election,
        // all on the same in-memory backend, the way two processes would share a database.
        using var backend = new InMemoryLeaderElectionProvider(NullLogger<InMemoryLeaderElectionProvider>.Instance, clock);

        using IHost hostA = BuildSharedBackendHost(backend);
        using IHost hostB = BuildSharedBackendHost(backend);

        ILeaderElectionService schedulerA = hostA.Services.GetRequiredKeyedService<ILeaderElectionService>("scheduler");
        ILeaderElectionService cleanupA = hostA.Services.GetRequiredKeyedService<ILeaderElectionService>("cleanup");
        ILeaderElectionService schedulerB = hostB.Services.GetRequiredKeyedService<ILeaderElectionService>("scheduler");
        ILeaderElectionService cleanupB = hostB.Services.GetRequiredKeyedService<ILeaderElectionService>("cleanup");

        await hostA.StartAsync();
        await TestHelpers.WaitForConditionAsync(() => schedulerA.IsLeader && cleanupA.IsLeader, WaitTimeout, CancellationToken.None);

        await hostB.StartAsync();
        await clock.RunTicksAsync(LeaseLoopOf(cleanupB), Tick, ticks: 5); // Several election intervals.
        schedulerB.IsLeader.ShouldBeFalse();
        cleanupB.IsLeader.ShouldBeFalse();

        // Act: instance A leaves only the "cleanup" election.
        await cleanupA.StopAsync();

        // Assert: instance B takes over "cleanup" on its next election tick, and "scheduler" is not affected.
        await clock.AdvanceAndWaitForTickAsync(LeaseLoopOf(cleanupB), Tick);
        cleanupB.IsLeader.ShouldBeTrue();
        schedulerA.IsLeader.ShouldBeTrue();
        schedulerB.IsLeader.ShouldBeFalse();
        (await backend.GetCurrentLeaderAsync("scheduler"))!.LeaderId.ShouldBe(schedulerA.ParticipantId);
        (await backend.GetCurrentLeaderAsync("cleanup"))!.LeaderId.ShouldBe(cleanupB.ParticipantId);

        await hostB.StopAsync();
        await hostA.StopAsync();
    }

    [Fact]
    public void KeyedElections_ShouldEachHaveExactlyOneHostedService()
    {
        // Arrange
        using IHost host = BuildHost(services =>
        {
            services.AddKeyedInMemoryLeaderElection("scheduler");
            services.AddKeyedInMemoryLeaderElection("cleanup");
        });

        ILeaderElectionService scheduler = host.Services.GetRequiredKeyedService<ILeaderElectionService>("scheduler");
        ILeaderElectionService cleanup = host.Services.GetRequiredKeyedService<ILeaderElectionService>("cleanup");

        // Act
        List<IHostedService> hostedElections = host.Services.GetServices<IHostedService>()
            .Where(service => service is ILeaderElectionService)
            .ToList();

        // Assert
        hostedElections.Count.ShouldBe(2);
        hostedElections.Count(service => ReferenceEquals(service, scheduler)).ShouldBe(1);
        hostedElections.Count(service => ReferenceEquals(service, cleanup)).ShouldBe(1);
    }

    [Fact]
    public void KeyedElections_ShouldEachHaveTheirOwnProvider()
    {
        // Arrange
        using IHost host = BuildHost(services =>
        {
            services.AddKeyedInMemoryLeaderElection("scheduler");
            services.AddKeyedInMemoryLeaderElection("cleanup");
        });

        // Act
        ILeaderElectionProvider scheduler = host.Services.GetRequiredKeyedService<ILeaderElectionProvider>("scheduler");
        ILeaderElectionProvider cleanup = host.Services.GetRequiredKeyedService<ILeaderElectionProvider>("cleanup");

        // Assert
        scheduler.ShouldBeOfType<InMemoryLeaderElectionProvider>();
        cleanup.ShouldBeOfType<InMemoryLeaderElectionProvider>();
        scheduler.ShouldNotBeSameAs(cleanup);
        host.Services.GetService<ILeaderElectionProvider>().ShouldBeNull();
        host.Services.GetService<ILeaderElectionService>().ShouldBeNull();
    }

    [Fact]
    public void KeyedElection_ElectionGroup_ShouldDefaultToName()
    {
        // Arrange
        using IHost host = BuildHost(services =>
        {
            services.AddKeyedInMemoryLeaderElection("scheduler");
            services.AddKeyedInMemoryLeaderElection("cleanup", options => options.ElectionGroup = "custom-group");
        });

        // Act
        IOptionsMonitor<LeaderElectionOptions> options = host.Services.GetRequiredService<IOptionsMonitor<LeaderElectionOptions>>();

        // Assert
        options.Get("scheduler").ElectionGroup.ShouldBe("scheduler");
        options.Get("cleanup").ElectionGroup.ShouldBe("custom-group");
        options.Get(Options.DefaultName).ElectionGroup.ShouldBe("default");
    }

    [Fact]
    public void KeyedElection_ShouldNotUseUnkeyedOptions()
    {
        // Arrange
        using IHost host = BuildHost(services =>
        {
            services.AddInMemoryLeaderElection(options =>
            {
                options.ElectionGroup = "unkeyed-group";
                options.ParticipantId = "unkeyed-participant";
            });
            services.AddKeyedInMemoryLeaderElection("scheduler", options => options.ParticipantId = "scheduler-participant");
        });

        // Act
        ILeaderElectionService unkeyed = host.Services.GetRequiredService<ILeaderElectionService>();
        ILeaderElectionService scheduler = host.Services.GetRequiredKeyedService<ILeaderElectionService>("scheduler");

        // Assert
        unkeyed.ParticipantId.ShouldBe("unkeyed-participant");
        scheduler.ParticipantId.ShouldBe("scheduler-participant");
    }

    [Fact]
    public async Task UnkeyedAndKeyedElections_ShouldWorkTogether()
    {
        // Arrange
        using IHost host = BuildHost(services =>
        {
            services.AddInMemoryLeaderElection(FastTimings);
            services.AddKeyedInMemoryLeaderElection("scheduler", FastTimings);
            services.AddKeyedInMemoryLeaderElection("cleanup", FastTimings);
        });

        ILeaderElectionService unkeyed = host.Services.GetRequiredService<ILeaderElectionService>();
        ILeaderElectionService scheduler = host.Services.GetRequiredKeyedService<ILeaderElectionService>("scheduler");
        ILeaderElectionService cleanup = host.Services.GetRequiredKeyedService<ILeaderElectionService>("cleanup");

        // Assert: each election has exactly one hosted service.
        List<IHostedService> hostedElections = host.Services.GetServices<IHostedService>()
            .Where(service => service is ILeaderElectionService)
            .ToList();
        hostedElections.Count.ShouldBe(3);
        hostedElections.Count(service => ReferenceEquals(service, unkeyed)).ShouldBe(1);
        hostedElections.Count(service => ReferenceEquals(service, scheduler)).ShouldBe(1);
        hostedElections.Count(service => ReferenceEquals(service, cleanup)).ShouldBe(1);

        // Act
        await host.StartAsync();

        // Assert: all three elections run.
        await TestHelpers.WaitForConditionAsync(
            () => unkeyed.IsLeader && scheduler.IsLeader && cleanup.IsLeader,
            WaitTimeout,
            CancellationToken.None);

        await host.StopAsync();
    }

    [Fact]
    public void KeyedElection_ShouldBeInjectableWithFromKeyedServices()
    {
        // Arrange
        using IHost host = BuildHost(services =>
        {
            services.AddKeyedInMemoryLeaderElection("scheduler");
            services.AddKeyedInMemoryLeaderElection("cleanup");
            services.AddSingleton<CleanupJob>();
        });

        // Act
        CleanupJob job = host.Services.GetRequiredService<CleanupJob>();

        // Assert
        job.Election.ShouldBeSameAs(host.Services.GetRequiredKeyedService<ILeaderElectionService>("cleanup"));
    }

    [Fact]
    public async Task KeyedFileSystemElections_ShouldEachUseTheirOwnProviderOptions()
    {
        // Arrange
        string root = Path.Combine(Path.GetTempPath(), "multilock-keyed-" + Guid.NewGuid().ToString("N"));
        string schedulerDirectory = Path.Combine(root, "scheduler");
        string cleanupDirectory = Path.Combine(root, "cleanup");

        try
        {
            using IHost host = BuildHost(services =>
            {
                services.AddKeyedFileSystemLeaderElection("scheduler", schedulerDirectory, FastTimings);
                services.AddKeyedFileSystemLeaderElection("cleanup", cleanupDirectory, FastTimings);
            });

            ILeaderElectionService scheduler = host.Services.GetRequiredKeyedService<ILeaderElectionService>("scheduler");
            ILeaderElectionService cleanup = host.Services.GetRequiredKeyedService<ILeaderElectionService>("cleanup");

            // Act
            await host.StartAsync();
            await TestHelpers.WaitForConditionAsync(() => scheduler.IsLeader && cleanup.IsLeader, WaitTimeout, CancellationToken.None);

            // Assert: each election wrote its leader file to its own directory.
            Directory.EnumerateFiles(schedulerDirectory).ShouldNotBeEmpty();
            Directory.EnumerateFiles(cleanupDirectory).ShouldNotBeEmpty();

            IOptionsMonitor<FileSystemLeaderElectionOptions> options =
                host.Services.GetRequiredService<IOptionsMonitor<FileSystemLeaderElectionOptions>>();
            options.Get("scheduler").DirectoryPath.ShouldBe(schedulerDirectory);
            options.Get("cleanup").DirectoryPath.ShouldBe(cleanupDirectory);

            await host.StopAsync();
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SecondUnkeyedRegistration_ShouldThrowInvalidOperationException()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddInMemoryLeaderElection(options => options.ElectionGroup = "first");

        // Act & Assert
        InvalidOperationException exception = Should.Throw<InvalidOperationException>(() =>
            services.AddInMemoryLeaderElection(options => options.ElectionGroup = "second"));
        exception.Message.ShouldContain("AddKeyedLeaderElection");
        exception.Message.ShouldContain("FromKeyedServices");
    }

    public static TheoryData<Action<IServiceCollection>> SecondUnkeyedRegistrations => new()
    {
        services => services.AddLeaderElection(),
        services => services.AddLeaderElection<InMemoryLeaderElectionProvider>(),
        services => services.AddLeaderElection(serviceProvider =>
            new InMemoryLeaderElectionProvider(NullLogger<InMemoryLeaderElectionProvider>.Instance)),
        services => services.AddInMemoryLeaderElection(),
        services => services.AddFileSystemLeaderElection(Path.GetTempPath()),
    };

    [Theory]
    [MemberData(nameof(SecondUnkeyedRegistrations))]
    public void SecondUnkeyedRegistration_WithAnyOverload_ShouldThrowInvalidOperationException(Action<IServiceCollection> register)
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddInMemoryLeaderElection();

        // Act & Assert
        Should.Throw<InvalidOperationException>(() => register(services));
    }

    [Fact]
    public void SecondUnkeyedRegistration_ShouldNotAddAnotherHostedService()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddInMemoryLeaderElection();
        int countBefore = services.Count;

        // Act
        Should.Throw<InvalidOperationException>(() => services.AddLeaderElection<InMemoryLeaderElectionProvider>());

        // Assert
        services.Count.ShouldBe(countBefore);
    }

    [Fact]
    public void DuplicateKey_ShouldThrowInvalidOperationException()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddKeyedInMemoryLeaderElection("scheduler");
        int countBefore = services.Count;

        // Act & Assert
        InvalidOperationException exception = Should.Throw<InvalidOperationException>(() =>
            services.AddKeyedFileSystemLeaderElection("scheduler", Path.GetTempPath()));
        exception.Message.ShouldContain("'scheduler'");
        services.Count.ShouldBe(countBefore);
    }

    [Fact]
    public void KeyedRegistration_ShouldNotBlockUnkeyedRegistration()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddKeyedInMemoryLeaderElection("scheduler");

        // Act & Assert
        Should.NotThrow(() => services.AddInMemoryLeaderElection());
        Should.NotThrow(() => services.AddKeyedInMemoryLeaderElection("cleanup"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void KeyedRegistration_WithEmptyName_ShouldThrowArgumentException(string name)
    {
        var services = new ServiceCollection();

        ArgumentException exception = Should.Throw<ArgumentException>(() => services.AddKeyedInMemoryLeaderElection(name));
        exception.ParamName.ShouldBe("name");
    }

    [Fact]
    public void KeyedRegistration_WithNullName_ShouldThrowArgumentNullException()
    {
        var services = new ServiceCollection();

        ArgumentNullException exception = Should.Throw<ArgumentNullException>(() => services.AddKeyedInMemoryLeaderElection(null!));
        exception.ParamName.ShouldBe("name");
    }

    [Fact]
    public void KeyedRegistration_WithNullServices_ShouldThrowArgumentNullException()
    {
        IServiceCollection? services = null;

        ArgumentNullException exception = Should.Throw<ArgumentNullException>(() => services!.AddKeyedInMemoryLeaderElection("scheduler"));
        exception.ParamName.ShouldBe("services");
    }

    [Fact]
    public void KeyedRegistration_WithNullProviderFactory_ShouldThrowArgumentNullException()
    {
        var services = new ServiceCollection();

        ArgumentNullException exception = Should.Throw<ArgumentNullException>(() =>
            services.AddKeyedLeaderElection("scheduler", providerFactory: null!));
        exception.ParamName.ShouldBe("providerFactory");
    }

    [Fact]
    public void KeyedElection_Options_ShouldHaveTheDefaults()
    {
        // Arrange
        using IHost host = BuildHost(services => services.AddKeyedInMemoryLeaderElection("scheduler"));

        // Act
        LeaderElectionOptions options = host.Services.GetRequiredService<IOptionsMonitor<LeaderElectionOptions>>().Get("scheduler");

        // Assert
        var defaults = new LeaderElectionOptions();
        options.HeartbeatInterval.ShouldBe(defaults.HeartbeatInterval);
        options.LockTimeout.ShouldBe(defaults.LockTimeout);
        options.ElectionInterval.ShouldBe(defaults.ElectionInterval);
        options.AutoStart.ShouldBeTrue();
    }

    [Fact]
    public void KeyedElection_WithInvalidOptions_ShouldThrowWhenResolved()
    {
        // Arrange
        using IHost host = BuildHost(services => services.AddKeyedInMemoryLeaderElection("scheduler", options =>
        {
            options.HeartbeatInterval = TimeSpan.FromSeconds(10);
            options.LockTimeout = TimeSpan.FromSeconds(5);
        }));

        // Act & Assert
        Should.Throw<ArgumentException>(() => host.Services.GetRequiredKeyedService<ILeaderElectionService>("scheduler"))
            .ParamName.ShouldBe(nameof(LeaderElectionOptions.LockTimeout));
    }

    [Fact]
    public async Task KeyedElection_WithAutoStartFalse_ShouldNotParticipateUntilAcquired()
    {
        // Arrange: "manual" does not start on its own, "auto" does.
        using IHost host = BuildHost(services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddKeyedInMemoryLeaderElection("manual", options =>
            {
                FastTimings(options);
                options.AutoStart = false;
            });
            services.AddKeyedInMemoryLeaderElection("auto", FastTimings);
        });

        ILeaderElectionService manual = host.Services.GetRequiredKeyedService<ILeaderElectionService>("manual");
        ILeaderElectionService auto = host.Services.GetRequiredKeyedService<ILeaderElectionService>("auto");

        // Act
        await host.StartAsync();
        auto.IsLeader.ShouldBeTrue();
        await clock.RunTicksAsync(LeaseLoopOf(auto), Tick, ticks: 5); // Several election intervals.

        // Assert
        LeaseLoopOf(manual).IsRunning.ShouldBeFalse();
        manual.IsLeader.ShouldBeFalse();
        (await host.Services.GetRequiredKeyedService<ILeaderElectionProvider>("manual").GetCurrentLeaderAsync("manual")).ShouldBeNull();

        LeadershipAcquisitionResult result = await manual.TryAcquireLeadershipWithResultAsync();
        result.Status.ShouldBe(LeadershipAcquisitionStatus.Acquired);
        manual.IsLeader.ShouldBeTrue();
        auto.IsLeader.ShouldBeTrue();

        await host.StopAsync();
    }

    [Fact]
    public async Task KeyedElection_StepDown_ShouldOnlyAffectThatElection()
    {
        // Arrange: two application instances on the same backend. Instance A leads both elections.
        using var backend = new InMemoryLeaderElectionProvider(NullLogger<InMemoryLeaderElectionProvider>.Instance, clock);

        using IHost hostA = BuildSharedBackendHost(backend);
        using IHost hostB = BuildSharedBackendHost(backend);

        ILeaderElectionService schedulerA = hostA.Services.GetRequiredKeyedService<ILeaderElectionService>("scheduler");
        ILeaderElectionService cleanupA = hostA.Services.GetRequiredKeyedService<ILeaderElectionService>("cleanup");
        ILeaderElectionService schedulerB = hostB.Services.GetRequiredKeyedService<ILeaderElectionService>("scheduler");
        ILeaderElectionService cleanupB = hostB.Services.GetRequiredKeyedService<ILeaderElectionService>("cleanup");

        await hostA.StartAsync();
        await TestHelpers.WaitForConditionAsync(() => schedulerA.IsLeader && cleanupA.IsLeader, WaitTimeout, CancellationToken.None);
        await hostB.StartAsync();

        // Act: instance A steps down from "cleanup" only.
        await cleanupA.StepDownAsync();

        // Assert: instance B takes over "cleanup" on its next election tick, A does not try again, and
        // "scheduler" is not affected.
        await clock.AdvanceAndWaitForTickAsync(LeaseLoopOf(cleanupB), Tick);
        cleanupB.IsLeader.ShouldBeTrue();
        await clock.RunTicksAsync(LeaseLoopOf(cleanupB), Tick, ticks: 5); // Several election intervals.
        LeaseLoopOf(cleanupA).IsRunning.ShouldBeFalse();
        cleanupA.IsLeader.ShouldBeFalse();
        schedulerA.IsLeader.ShouldBeTrue();
        schedulerB.IsLeader.ShouldBeFalse();

        LeadershipAcquisitionResult result = await cleanupA.TryAcquireLeadershipWithResultAsync();
        result.Status.ShouldBe(LeadershipAcquisitionStatus.HeldByOther);
        result.CurrentLeader.ShouldNotBeNull();
        result.CurrentLeader.LeaderId.ShouldBe(cleanupB.ParticipantId);

        await hostB.StopAsync();
        await hostA.StopAsync();
    }

    [Fact]
    public void UnkeyedRegistration_ShouldBeUnchanged()
    {
        // Arrange
        using IHost host = BuildHost(services =>
            services.AddInMemoryLeaderElection(options => options.ElectionGroup = "my-group"));

        // Act
        ILeaderElectionService service = host.Services.GetRequiredService<ILeaderElectionService>();
        List<IHostedService> hostedElections = host.Services.GetServices<IHostedService>()
            .Where(hosted => hosted is ILeaderElectionService)
            .ToList();

        // Assert
        service.ShouldBeOfType<LeaderElectionService>();
        host.Services.GetRequiredService<ILeaderElectionProvider>().ShouldBeOfType<InMemoryLeaderElectionProvider>();
        hostedElections.Count.ShouldBe(1);
        hostedElections[0].ShouldBeSameAs(service);
        host.Services.GetRequiredService<IOptions<LeaderElectionOptions>>().Value.ElectionGroup.ShouldBe("my-group");
    }

    private static void FastTimings(LeaderElectionOptions options)
    {
        options.HeartbeatInterval = Tick;
        options.LockTimeout = TimeSpan.FromMilliseconds(300);
        options.ElectionInterval = Tick;
    }

    private static LeaseLoop LeaseLoopOf(ILeaderElectionService election) => ((LeaderElectionService)election).LeaseLoop;

    private static IHost BuildHost(Action<IServiceCollection> configureServices)
    {
        return new HostBuilder()
            .ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning))
            .ConfigureServices(configureServices)
            .Build();
    }

    /// <summary>
    /// Fast election and heartbeat, but a long lock timeout. The shared-backend tests check that the
    /// other instance does NOT take over an election that is still led, and they hand over leadership
    /// only by releasing it (StopAsync or StepDownAsync), never by letting the lock expire. With the
    /// 300 ms lock timeout of <see cref="FastTimings"/>, a heartbeat delayed by a busy machine let the
    /// other instance take over a healthy leader's election, and those checks failed.
    /// </summary>
    private static void SharedBackendTimings(LeaderElectionOptions options)
    {
        FastTimings(options);
        options.LockTimeout = TimeSpan.FromSeconds(10);
    }

    /// <summary>
    /// Builds an application instance with a "scheduler" and a "cleanup" election on the shared backend. The
    /// instance runs on the fake clock of the test; create the backend on the same clock.
    /// </summary>
    private IHost BuildSharedBackendHost(ILeaderElectionProvider backend)
    {
        return BuildHost(services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddKeyedLeaderElection("scheduler", _ => new NonDisposingProvider(backend), SharedBackendTimings);
            services.AddKeyedLeaderElection("cleanup", _ => new NonDisposingProvider(backend), SharedBackendTimings);
        });
    }

    private sealed class CleanupJob([FromKeyedServices("cleanup")] ILeaderElectionService election)
    {
        public ILeaderElectionService Election { get; } = election;
    }

    /// <summary>
    /// Shares one provider between hosts without letting each host dispose it.
    /// </summary>
    private sealed class NonDisposingProvider(ILeaderElectionProvider inner) : ILeaderElectionProvider
    {
        public Task<bool> TryAcquireLeadershipAsync(string electionGroup, string participantId,
            IReadOnlyDictionary<string, string> metadata, TimeSpan lockTimeout, CancellationToken cancellationToken = default) =>
            inner.TryAcquireLeadershipAsync(electionGroup, participantId, metadata, lockTimeout, cancellationToken);

        public Task ReleaseLeadershipAsync(string electionGroup, string participantId, CancellationToken cancellationToken = default) =>
            inner.ReleaseLeadershipAsync(electionGroup, participantId, cancellationToken);

        public Task<bool> UpdateHeartbeatAsync(string electionGroup, string participantId,
            IReadOnlyDictionary<string, string> metadata, CancellationToken cancellationToken = default) =>
            inner.UpdateHeartbeatAsync(electionGroup, participantId, metadata, cancellationToken);

        public Task<LeaderInfo?> GetCurrentLeaderAsync(string electionGroup, CancellationToken cancellationToken = default) =>
            inner.GetCurrentLeaderAsync(electionGroup, cancellationToken);

        public Task<bool> IsLeaderAsync(string electionGroup, string participantId, CancellationToken cancellationToken = default) =>
            inner.IsLeaderAsync(electionGroup, participantId, cancellationToken);

        public Task<bool> HealthCheckAsync(CancellationToken cancellationToken = default) =>
            inner.HealthCheckAsync(cancellationToken);

        public void Dispose()
        {
        }
    }
}
