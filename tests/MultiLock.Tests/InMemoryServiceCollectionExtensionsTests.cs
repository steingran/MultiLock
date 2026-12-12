using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using MultiLock.InMemory;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

public class InMemoryServiceCollectionExtensionsTests
{
    [Fact]
    public void AddInMemoryLeaderElection_WithNullServices_ShouldThrowArgumentNullException()
    {
        // Arrange
        IServiceCollection? services = null;

        // Act & Assert
        ArgumentNullException exception = Should.Throw<ArgumentNullException>(() =>
            services!.AddInMemoryLeaderElection());
        exception.ParamName.ShouldBe("services");
    }

    [Fact]
    public void AddInMemoryLeaderElection_WithValidServices_ShouldRegisterProvider()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();

        // Act
        IServiceCollection result = services.AddInMemoryLeaderElection();

        // Assert
        result.ShouldNotBeNull();
        result.ShouldBe(services);

        ServiceProvider provider = services.BuildServiceProvider();
        ILeaderElectionProvider? leaderElectionProvider = provider.GetService<ILeaderElectionProvider>();
        leaderElectionProvider.ShouldNotBeNull();
        leaderElectionProvider.ShouldBeOfType<InMemoryLeaderElectionProvider>();
    }

    [Fact]
    public void AddInMemoryLeaderElection_WithConfigureOptions_ShouldRegisterProviderAndConfigureOptions()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();

        // Act
        IServiceCollection result = services.AddInMemoryLeaderElection(options =>
        {
            options.ElectionGroup = "test-group";
            options.ParticipantId = "test-participant";
            options.HeartbeatInterval = TimeSpan.FromSeconds(10);
        });

        // Assert
        result.ShouldNotBeNull();
        result.ShouldBe(services);

        ServiceProvider provider = services.BuildServiceProvider();
        ILeaderElectionProvider? leaderElectionProvider = provider.GetService<ILeaderElectionProvider>();
        leaderElectionProvider.ShouldNotBeNull();
        leaderElectionProvider.ShouldBeOfType<InMemoryLeaderElectionProvider>();
    }

    [Fact]
    public void AddInMemoryLeaderElection_WithNullConfigureOptions_ShouldRegisterProvider()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();

        // Act
        IServiceCollection result = services.AddInMemoryLeaderElection(configureOptions: null);

        // Assert
        result.ShouldNotBeNull();
        result.ShouldBe(services);

        ServiceProvider provider = services.BuildServiceProvider();
        ILeaderElectionProvider? leaderElectionProvider = provider.GetService<ILeaderElectionProvider>();
        leaderElectionProvider.ShouldNotBeNull();
        leaderElectionProvider.ShouldBeOfType<InMemoryLeaderElectionProvider>();
    }

    [Fact]
    public void AddInMemoryLeaderElection_SecondCall_ShouldThrowInvalidOperationException()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInMemoryLeaderElection();

        // Act & Assert
        Should.Throw<InvalidOperationException>(() =>
            services.AddInMemoryLeaderElection(options => options.ElectionGroup = "group1"));
    }

    // AddInMemorySemaphore tests

    [Fact]
    public void AddInMemorySemaphore_WithNullServices_ShouldThrowArgumentNullException()
    {
        IServiceCollection? services = null;
        Should.Throw<ArgumentNullException>(() => services!.AddInMemorySemaphore())
            .ParamName.ShouldBe("services");
    }

    [Fact]
    public void AddInMemorySemaphore_WithValidServices_ShouldRegisterProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInMemorySemaphore(o => o.SemaphoreName = "test-sem");

        ServiceProvider provider = services.BuildServiceProvider();
        ISemaphoreProvider? semaphoreProvider = provider.GetService<ISemaphoreProvider>();
        semaphoreProvider.ShouldNotBeNull();
        semaphoreProvider.ShouldBeOfType<InMemorySemaphoreProvider>();
        provider.GetService<ISemaphoreService>().ShouldNotBeNull();
    }

    [Fact]
    public void AddInMemorySemaphore_WithConfigureOptions_ShouldSucceed()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInMemorySemaphore(o =>
        {
            o.SemaphoreName = "test-sem";
            o.MaxCount = 3;
        });

        ServiceProvider provider = services.BuildServiceProvider();
        provider.GetService<ISemaphoreService>().ShouldNotBeNull();
    }

    [Fact]
    public void AddInMemorySemaphore_WithNullConfigureOptions_ShouldSucceed()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        // Null configureOptions means SemaphoreName stays at default;
        // SemaphoreService validation is deferred until resolution.
        // Only verify the provider itself is registered eagerly.
        services.AddInMemorySemaphore(configureOptions: null);

        ServiceProvider provider = services.BuildServiceProvider();
        ISemaphoreProvider? semaphoreProvider = provider.GetService<ISemaphoreProvider>();
        semaphoreProvider.ShouldNotBeNull();
        semaphoreProvider.ShouldBeOfType<InMemorySemaphoreProvider>();
    }

    [Fact]
    public void AddInMemoryLeaderElection_WithoutTimeProvider_RegistersSystemClock()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();

        // Act
        services.AddInMemoryLeaderElection();
        services.AddInMemorySemaphore();

        // Assert: both registrations share the one system clock.
        using ServiceProvider provider = services.BuildServiceProvider();
        provider.GetRequiredService<TimeProvider>().ShouldBeSameAs(TimeProvider.System);
        provider.GetServices<TimeProvider>().ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddInMemoryLeaderElection_WithRegisteredTimeProvider_ServiceAndProviderUseThatClock(bool keyed)
    {
        // Arrange: the application registers its own clock.
        var clock = new FakeTimeProvider();
        TimeSpan heartbeatInterval = TimeSpan.FromSeconds(1);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        Action<LeaderElectionOptions> configure = options =>
        {
            options.ElectionGroup = "clock-group";
            options.ParticipantId = "clock-participant";
            options.HeartbeatInterval = heartbeatInterval;
        };
        if (keyed)
            services.AddKeyedInMemoryLeaderElection("clock-election", configure);
        else
            services.AddInMemoryLeaderElection(configure);

        await using ServiceProvider provider = services.BuildServiceProvider();
        var service = (LeaderElectionService)(keyed
            ? provider.GetRequiredKeyedService<ILeaderElectionService>("clock-election")
            : provider.GetRequiredService<ILeaderElectionService>());
        ILeaderElectionProvider leaderElectionProvider = keyed
            ? provider.GetRequiredKeyedService<ILeaderElectionProvider>("clock-election")
            : provider.GetRequiredService<ILeaderElectionProvider>();
        DateTimeOffset start = clock.GetUtcNow();

        // Act
        await service.StartAsync();

        // Assert: the service and the provider both took the time from the registered clock.
        service.IsLeader.ShouldBeTrue();
        service.CurrentStatus.CurrentLeader.ShouldNotBeNull().LeadershipAcquiredAt.ShouldBe(start);
        (await leaderElectionProvider.GetCurrentLeaderAsync("clock-group")).ShouldNotBeNull().LastHeartbeat.ShouldBe(start);

        // The heartbeat comes when the registered clock reaches the interval, and the provider records that time.
        await clock.AdvanceAndWaitForTickAsync(service.LeaseLoop, heartbeatInterval);
        (await leaderElectionProvider.GetCurrentLeaderAsync("clock-group")).ShouldNotBeNull()
            .LastHeartbeat.ShouldBe(start + heartbeatInterval);

        await service.StopAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddInMemorySemaphore_WithRegisteredTimeProvider_ServiceAndProviderUseThatClock(bool keyed)
    {
        // Arrange: the application registers its own clock.
        var clock = new FakeTimeProvider();
        TimeSpan heartbeatInterval = TimeSpan.FromSeconds(1);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        Action<SemaphoreOptions> configure = options =>
        {
            options.SemaphoreName = "clock-semaphore";
            options.MaxCount = 1;
            options.HeartbeatInterval = heartbeatInterval;
        };
        if (keyed)
            services.AddKeyedInMemorySemaphore("clock-semaphore", configure);
        else
            services.AddInMemorySemaphore(configure);

        await using ServiceProvider provider = services.BuildServiceProvider();
        var service = (SemaphoreService)(keyed
            ? provider.GetRequiredKeyedService<ISemaphoreService>("clock-semaphore")
            : provider.GetRequiredService<ISemaphoreService>());
        ISemaphoreProvider semaphoreProvider = keyed
            ? provider.GetRequiredKeyedService<ISemaphoreProvider>("clock-semaphore")
            : provider.GetRequiredService<ISemaphoreProvider>();
        DateTimeOffset start = clock.GetUtcNow();

        // Act
        await service.StartAsync();

        // Assert: the provider took the time of the slot from the registered clock.
        service.IsHolding.ShouldBeTrue();
        SemaphoreHolder holder = (await semaphoreProvider.GetHoldersAsync("clock-semaphore")).ShouldHaveSingleItem();
        holder.AcquiredAt.ShouldBe(start);
        holder.LastHeartbeat.ShouldBe(start);

        // The heartbeat comes when the registered clock reaches the interval, and the provider records that time.
        await clock.AdvanceAndWaitForTickAsync(service.LeaseLoop, heartbeatInterval);
        (await semaphoreProvider.GetHoldersAsync("clock-semaphore")).ShouldHaveSingleItem()
            .LastHeartbeat.ShouldBe(start + heartbeatInterval);

        await service.StopAsync();
    }
}
