using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MultiLock.InMemory;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

/// <summary>
/// Tests for registering more than one semaphore in the same application (keyed semaphores).
/// </summary>
public class KeyedSemaphoreTests
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task TwoKeyedSemaphores_ShouldBeIndependent()
    {
        // Arrange
        using IHost host = BuildHost(services =>
        {
            services.AddKeyedInMemorySemaphore("nightly-report", OnDemand);
            services.AddKeyedInMemorySemaphore("data-migration", OnDemand);
        });

        ISemaphoreService report = host.Services.GetRequiredKeyedService<ISemaphoreService>("nightly-report");
        ISemaphoreService migration = host.Services.GetRequiredKeyedService<ISemaphoreService>("data-migration");
        await host.StartAsync();

        // Act and assert: holding one semaphore does not block the other.
        report.ShouldNotBeSameAs(migration);
        (await report.TryAcquireAsync()).ShouldBeTrue();
        migration.IsHolding.ShouldBeFalse();
        (await migration.TryAcquireAsync()).ShouldBeTrue();

        // Releasing one semaphore does not release the other.
        await report.ReleaseAsync();
        report.IsHolding.ShouldBeFalse();
        migration.IsHolding.ShouldBeTrue();

        await migration.ReleaseAsync();
        await host.StopAsync();
    }

    [Fact]
    public async Task TwoKeyedSemaphores_OnSharedBackend_ShouldLockIndependently()
    {
        // Arrange: two application instances, each with the locks "a" and "b", all on the same
        // in-memory backend, the way two processes would share a database.
        var backend = new InMemorySemaphoreProvider(NullLogger<InMemorySemaphoreProvider>.Instance);

        using IHost hostA = BuildSharedBackendHost(backend);
        using IHost hostB = BuildSharedBackendHost(backend);

        ISemaphoreService lockA1 = hostA.Services.GetRequiredKeyedService<ISemaphoreService>("a");
        ISemaphoreService lockB1 = hostA.Services.GetRequiredKeyedService<ISemaphoreService>("b");
        ISemaphoreService lockA2 = hostB.Services.GetRequiredKeyedService<ISemaphoreService>("a");
        ISemaphoreService lockB2 = hostB.Services.GetRequiredKeyedService<ISemaphoreService>("b");

        await hostA.StartAsync();
        await hostB.StartAsync();

        // Act and assert: the first instance holds "a". The second instance cannot take "a", but it can take "b".
        (await lockA1.TryAcquireAsync()).ShouldBeTrue();
        (await lockA2.TryAcquireAsync()).ShouldBeFalse();
        (await lockB2.TryAcquireAsync()).ShouldBeTrue();
        (await lockB1.TryAcquireAsync()).ShouldBeFalse();

        // The name of each semaphore reached the backend.
        TimeSpan slotTimeout = new SemaphoreOptions().HeartbeatTimeout;
        (await backend.IsHoldingAsync("a", lockA1.HolderId)).ShouldBeTrue();
        (await backend.IsHoldingAsync("b", lockB2.HolderId)).ShouldBeTrue();
        (await backend.GetCurrentCountAsync("a", slotTimeout)).ShouldBe(1);
        (await backend.GetCurrentCountAsync("b", slotTimeout)).ShouldBe(1);

        // After the first instance releases "a", the second instance can take it.
        await lockA1.ReleaseAsync();
        (await lockA2.TryAcquireAsync()).ShouldBeTrue();
        lockB2.IsHolding.ShouldBeTrue();

        // Stop both hosts before one of them disposes the shared backend.
        await hostB.StopAsync();
        await hostA.StopAsync();
    }

    [Fact]
    public async Task KeyedSemaphores_WithAutoStart_ShouldEachAcquireAndReleaseTheirSlot()
    {
        // Arrange
        using IHost host = BuildHost(services =>
        {
            services.AddKeyedInMemorySemaphore("workers", FastTimings);
            services.AddKeyedInMemorySemaphore("reports", FastTimings);
            services.AddKeyedInMemorySemaphore("manual", OnDemand);
        });

        ISemaphoreService workers = host.Services.GetRequiredKeyedService<ISemaphoreService>("workers");
        ISemaphoreService reports = host.Services.GetRequiredKeyedService<ISemaphoreService>("reports");
        ISemaphoreService manual = host.Services.GetRequiredKeyedService<ISemaphoreService>("manual");
        ISemaphoreProvider workersProvider = host.Services.GetRequiredKeyedService<ISemaphoreProvider>("workers");

        // Act: the host starts each semaphore as a hosted service.
        await host.StartAsync();

        // Assert
        await TestHelpers.WaitForConditionAsync(() => workers.IsHolding && reports.IsHolding, WaitTimeout, CancellationToken.None);
        manual.IsHolding.ShouldBeFalse();
        (await workersProvider.IsHoldingAsync("workers", workers.HolderId)).ShouldBeTrue();

        // Act: the host stops each semaphore.
        await host.StopAsync();

        // Assert
        workers.IsHolding.ShouldBeFalse();
        reports.IsHolding.ShouldBeFalse();
        (await workersProvider.IsHoldingAsync("workers", workers.HolderId)).ShouldBeFalse();
    }

    [Fact]
    public void KeyedSemaphores_ShouldEachHaveExactlyOneHostedService()
    {
        // Arrange
        using IHost host = BuildHost(services =>
        {
            services.AddKeyedInMemorySemaphore("a");
            services.AddKeyedInMemorySemaphore("b");
        });

        ISemaphoreService a = host.Services.GetRequiredKeyedService<ISemaphoreService>("a");
        ISemaphoreService b = host.Services.GetRequiredKeyedService<ISemaphoreService>("b");

        // Act
        List<IHostedService> hostedSemaphores = HostedSemaphores(host);

        // Assert
        hostedSemaphores.Count.ShouldBe(2);
        hostedSemaphores.Count(service => ReferenceEquals(service, a)).ShouldBe(1);
        hostedSemaphores.Count(service => ReferenceEquals(service, b)).ShouldBe(1);
    }

    [Fact]
    public void KeyedSemaphores_ShouldEachHaveTheirOwnServiceAndProvider()
    {
        // Arrange
        using IHost host = BuildHost(services =>
        {
            services.AddKeyedInMemorySemaphore("a");
            services.AddKeyedInMemorySemaphore("b");
        });

        // Act
        ISemaphoreService serviceA = host.Services.GetRequiredKeyedService<ISemaphoreService>("a");
        ISemaphoreService serviceB = host.Services.GetRequiredKeyedService<ISemaphoreService>("b");
        ISemaphoreProvider providerA = host.Services.GetRequiredKeyedService<ISemaphoreProvider>("a");
        ISemaphoreProvider providerB = host.Services.GetRequiredKeyedService<ISemaphoreProvider>("b");

        // Assert
        serviceA.ShouldBeOfType<SemaphoreService>();
        serviceA.ShouldNotBeSameAs(serviceB);
        serviceA.ShouldBeSameAs(host.Services.GetRequiredKeyedService<ISemaphoreService>("a"));
        providerA.ShouldBeOfType<InMemorySemaphoreProvider>();
        providerB.ShouldBeOfType<InMemorySemaphoreProvider>();
        providerA.ShouldNotBeSameAs(providerB);
        host.Services.GetService<ISemaphoreProvider>().ShouldBeNull();
        host.Services.GetService<ISemaphoreService>().ShouldBeNull();
    }

    [Fact]
    public void KeyedSemaphore_SemaphoreName_ShouldDefaultToName()
    {
        // Arrange
        using IHost host = BuildHost(services =>
        {
            services.AddKeyedInMemorySemaphore("a");
            services.AddKeyedInMemorySemaphore("b", options => options.SemaphoreName = "custom-name");
        });

        // Act
        IOptionsMonitor<SemaphoreOptions> options = host.Services.GetRequiredService<IOptionsMonitor<SemaphoreOptions>>();

        // Assert
        options.Get("a").SemaphoreName.ShouldBe("a");
        options.Get("b").SemaphoreName.ShouldBe("custom-name");
        options.Get(Options.DefaultName).SemaphoreName.ShouldBe(string.Empty);
    }

    [Fact]
    public async Task KeyedSemaphore_WithCustomSemaphoreName_ShouldUseItInTheProvider()
    {
        // Arrange
        using IHost host = BuildHost(services =>
            services.AddKeyedInMemorySemaphore("a", options =>
            {
                OnDemand(options);
                options.SemaphoreName = "custom-name";
            }));

        ISemaphoreService service = host.Services.GetRequiredKeyedService<ISemaphoreService>("a");
        ISemaphoreProvider provider = host.Services.GetRequiredKeyedService<ISemaphoreProvider>("a");

        // Act
        (await service.TryAcquireAsync()).ShouldBeTrue();

        // Assert
        (await provider.IsHoldingAsync("custom-name", service.HolderId)).ShouldBeTrue();
        (await provider.IsHoldingAsync("a", service.HolderId)).ShouldBeFalse();

        await service.ReleaseAsync();
    }

    [Fact]
    public void KeyedSemaphore_Options_ShouldHaveTheDefaults()
    {
        // Arrange
        using IHost host = BuildHost(services => services.AddKeyedInMemorySemaphore("a"));
        var defaults = new SemaphoreOptions();

        // Act
        SemaphoreOptions options = host.Services.GetRequiredService<IOptionsMonitor<SemaphoreOptions>>().Get("a");

        // Assert
        options.MaxCount.ShouldBe(defaults.MaxCount);
        options.AutoStart.ShouldBe(defaults.AutoStart);
        options.HolderId.ShouldBeNull();
        options.HeartbeatInterval.ShouldBe(defaults.HeartbeatInterval);
        options.HeartbeatTimeout.ShouldBe(defaults.HeartbeatTimeout);
        options.AcquisitionInterval.ShouldBe(defaults.AcquisitionInterval);
    }

    [Fact]
    public void KeyedSemaphore_ShouldNotUseUnkeyedOptions()
    {
        // Arrange
        using IHost host = BuildHost(services =>
        {
            services.AddInMemorySemaphore(options =>
            {
                options.SemaphoreName = "unkeyed-name";
                options.HolderId = "unkeyed-holder";
                options.MaxCount = 7;
            });
            services.AddKeyedInMemorySemaphore("a", options => options.HolderId = "holder-a");
        });

        // Act
        ISemaphoreService unkeyed = host.Services.GetRequiredService<ISemaphoreService>();
        ISemaphoreService a = host.Services.GetRequiredKeyedService<ISemaphoreService>("a");
        IOptionsMonitor<SemaphoreOptions> options = host.Services.GetRequiredService<IOptionsMonitor<SemaphoreOptions>>();

        // Assert
        unkeyed.HolderId.ShouldBe("unkeyed-holder");
        a.HolderId.ShouldBe("holder-a");
        options.Get("a").SemaphoreName.ShouldBe("a");
        options.Get("a").MaxCount.ShouldBe(1);
        options.CurrentValue.SemaphoreName.ShouldBe("unkeyed-name");
        options.CurrentValue.MaxCount.ShouldBe(7);
    }

    [Fact]
    public void KeyedSemaphores_WithoutHolderId_ShouldEachGenerateTheirOwn()
    {
        // Arrange
        using IHost host = BuildHost(services =>
        {
            services.AddKeyedInMemorySemaphore("a");
            services.AddKeyedInMemorySemaphore("b");
            services.AddKeyedInMemorySemaphore("c", options => options.HolderId = "holder-c");
        });

        // Act
        string holderA = host.Services.GetRequiredKeyedService<ISemaphoreService>("a").HolderId;
        string holderB = host.Services.GetRequiredKeyedService<ISemaphoreService>("b").HolderId;
        string holderC = host.Services.GetRequiredKeyedService<ISemaphoreService>("c").HolderId;

        // Assert
        holderA.ShouldNotBeNullOrWhiteSpace();
        holderB.ShouldNotBeNullOrWhiteSpace();
        holderA.ShouldNotBe(holderB);
        holderC.ShouldBe("holder-c");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnkeyedAndKeyedSemaphores_ShouldWorkTogether(bool unkeyedFirst)
    {
        // Arrange
        using IHost host = BuildHost(services =>
        {
            if (unkeyedFirst)
                services.AddInMemorySemaphore(UnkeyedOnDemand);

            services.AddKeyedInMemorySemaphore("a", OnDemand);
            services.AddKeyedInMemorySemaphore("b", OnDemand);

            if (!unkeyedFirst)
                services.AddInMemorySemaphore(UnkeyedOnDemand);
        });

        ISemaphoreService unkeyed = host.Services.GetRequiredService<ISemaphoreService>();
        ISemaphoreService a = host.Services.GetRequiredKeyedService<ISemaphoreService>("a");
        ISemaphoreService b = host.Services.GetRequiredKeyedService<ISemaphoreService>("b");

        // Assert: each semaphore has exactly one hosted service.
        List<IHostedService> hostedSemaphores = HostedSemaphores(host);
        hostedSemaphores.Count.ShouldBe(3);
        hostedSemaphores.Count(service => ReferenceEquals(service, unkeyed)).ShouldBe(1);
        hostedSemaphores.Count(service => ReferenceEquals(service, a)).ShouldBe(1);
        hostedSemaphores.Count(service => ReferenceEquals(service, b)).ShouldBe(1);

        // Act and assert: all three semaphores work, each on its own.
        await host.StartAsync();
        (await unkeyed.TryAcquireAsync()).ShouldBeTrue();
        (await a.TryAcquireAsync()).ShouldBeTrue();
        (await b.TryAcquireAsync()).ShouldBeTrue();

        await a.ReleaseAsync();
        unkeyed.IsHolding.ShouldBeTrue();
        a.IsHolding.ShouldBeFalse();
        b.IsHolding.ShouldBeTrue();

        await host.StopAsync();
    }

    [Fact]
    public void KeyedSemaphore_ShouldBeInjectableWithFromKeyedServices()
    {
        // Arrange
        using IHost host = BuildHost(services =>
        {
            services.AddKeyedInMemorySemaphore("nightly-report");
            services.AddKeyedInMemorySemaphore("data-migration");
            services.AddSingleton<MigrationJob>();
        });

        // Act
        MigrationJob job = host.Services.GetRequiredService<MigrationJob>();

        // Assert
        job.Semaphore.ShouldBeSameAs(host.Services.GetRequiredKeyedService<ISemaphoreService>("data-migration"));
    }

    [Fact]
    public void KeyedSemaphore_WithProviderFactory_ShouldUseTheProviderFromTheFactory()
    {
        // Arrange
        var custom = new InMemorySemaphoreProvider(NullLogger<InMemorySemaphoreProvider>.Instance);
        int calls = 0;

        using IHost host = BuildHost(services =>
            services.AddKeyedSemaphore(
                "a",
                _ =>
                {
                    calls++;
                    return custom;
                }));

        // Act
        host.Services.GetRequiredKeyedService<ISemaphoreService>("a").ShouldNotBeNull();
        ISemaphoreProvider provider = host.Services.GetRequiredKeyedService<ISemaphoreProvider>("a");

        // Assert
        provider.ShouldBeSameAs(custom);
        calls.ShouldBe(1);
    }

    [Fact]
    public void DuplicateKey_ShouldThrowInvalidOperationException()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddKeyedInMemorySemaphore("a");
        int count = services.Count;

        // Act
        InvalidOperationException exception = Should.Throw<InvalidOperationException>(() => services.AddKeyedInMemorySemaphore("a"));

        // Assert
        exception.Message.ShouldContain("'a'");
        services.Count.ShouldBe(count);
    }

    [Fact]
    public void DuplicateKey_WithAnotherOverload_ShouldThrowInvalidOperationException()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddKeyedSemaphore<InMemorySemaphoreProvider>("a");

        // Act and assert
        Should.Throw<InvalidOperationException>(() =>
            services.AddKeyedSemaphore("a", _ => new InMemorySemaphoreProvider(NullLogger<InMemorySemaphoreProvider>.Instance)));
    }

    [Fact]
    public void KeyedSemaphore_ShouldNotCollideWithKeyedLeaderElectionOfTheSameName()
    {
        // Arrange
        using IHost host = BuildHost(services =>
        {
            services.AddKeyedInMemoryLeaderElection("cleanup", options => options.AutoStart = false);
            services.AddKeyedInMemorySemaphore("cleanup", OnDemand);
        });

        // Act and assert
        host.Services.GetRequiredKeyedService<ILeaderElectionService>("cleanup").ShouldNotBeNull();
        host.Services.GetRequiredKeyedService<ISemaphoreService>("cleanup").ShouldNotBeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void KeyedRegistration_WithEmptyName_ShouldThrowArgumentException(string name)
    {
        var services = new ServiceCollection();

        Should.Throw<ArgumentException>(() => services.AddKeyedInMemorySemaphore(name)).ParamName.ShouldBe("name");
        services.ShouldBeEmpty();
    }

    [Fact]
    public void KeyedRegistration_WithNullName_ShouldThrowArgumentNullException()
    {
        var services = new ServiceCollection();

        Should.Throw<ArgumentNullException>(() => services.AddKeyedInMemorySemaphore(null!)).ParamName.ShouldBe("name");
        services.ShouldBeEmpty();
    }

    [Fact]
    public void KeyedRegistration_WithNullServices_ShouldThrowArgumentNullException()
    {
        IServiceCollection? services = null;

        Should.Throw<ArgumentNullException>(() => services!.AddKeyedInMemorySemaphore("a")).ParamName.ShouldBe("services");
    }

    [Fact]
    public void KeyedRegistration_WithNullProviderFactory_ShouldThrowArgumentNullException()
    {
        var services = new ServiceCollection();

        Should.Throw<ArgumentNullException>(() =>
            services.AddKeyedSemaphore("a", (Func<IServiceProvider, ISemaphoreProvider>)null!))
            .ParamName.ShouldBe("providerFactory");
        services.ShouldBeEmpty();
    }

    [Fact]
    public void KeyedSemaphore_WithInvalidOptions_ShouldThrowWhenResolved()
    {
        // Arrange
        using IHost host = BuildHost(services =>
        {
            services.AddKeyedInMemorySemaphore("valid");
            services.AddKeyedInMemorySemaphore("invalid", options => options.MaxCount = 0);
        });

        // Act and assert: only the semaphore with the invalid options fails.
        host.Services.GetRequiredKeyedService<ISemaphoreService>("valid").ShouldNotBeNull();
        Should.Throw<ArgumentException>(() => host.Services.GetRequiredKeyedService<ISemaphoreService>("invalid"));
    }

    [Fact]
    public void UnkeyedRegistration_ShouldBeUnchanged()
    {
        // Arrange
        using IHost host = BuildHost(services =>
            services.AddInMemorySemaphore(options => options.SemaphoreName = "my-semaphore"));

        // Act
        ISemaphoreService service = host.Services.GetRequiredService<ISemaphoreService>();
        List<IHostedService> hostedSemaphores = HostedSemaphores(host);

        // Assert
        service.ShouldBeOfType<SemaphoreService>();
        host.Services.GetRequiredService<ISemaphoreProvider>().ShouldBeOfType<InMemorySemaphoreProvider>();
        hostedSemaphores.Count.ShouldBe(1);
        hostedSemaphores[0].ShouldBeSameAs(service);
        host.Services.GetRequiredService<IOptions<SemaphoreOptions>>().Value.SemaphoreName.ShouldBe("my-semaphore");
    }

    [Fact]
    public void SecondUnkeyedRegistration_ShouldStillBeAccepted()
    {
        // Arrange: the unkeyed registration never rejected a second call. That must not change.
        using IHost host = BuildHost(services =>
        {
            services.AddInMemorySemaphore(options => options.SemaphoreName = "first");
            services.AddInMemorySemaphore(options => options.MaxCount = 3);
        });

        // Act
        SemaphoreOptions options = host.Services.GetRequiredService<IOptions<SemaphoreOptions>>().Value;

        // Assert
        options.SemaphoreName.ShouldBe("first");
        options.MaxCount.ShouldBe(3);
        HostedSemaphores(host).Count.ShouldBe(1);
    }

    private static List<IHostedService> HostedSemaphores(IHost host)
    {
        return host.Services.GetServices<IHostedService>()
            .Where(service => service is ISemaphoreService)
            .ToList();
    }

    /// <summary>
    /// The caller acquires and releases the slot. Nothing happens in the background before the first
    /// acquisition, so the assertions do not depend on timing.
    /// </summary>
    private static void OnDemand(SemaphoreOptions options)
    {
        options.AutoStart = false;
    }

    private static void UnkeyedOnDemand(SemaphoreOptions options)
    {
        OnDemand(options);
        options.SemaphoreName = "unkeyed";
    }

    /// <summary>
    /// Fast acquisition, but a long heartbeat timeout, so a slow machine cannot make a held slot expire.
    /// </summary>
    private static void FastTimings(SemaphoreOptions options)
    {
        options.AcquisitionInterval = TimeSpan.FromMilliseconds(100);
        options.HeartbeatInterval = TimeSpan.FromMilliseconds(200);
        options.HeartbeatTimeout = TimeSpan.FromSeconds(30);
    }

    private static IHost BuildHost(Action<IServiceCollection> configureServices)
    {
        return new HostBuilder()
            .ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning))
            .ConfigureServices(configureServices)
            .Build();
    }

    private static IHost BuildSharedBackendHost(ISemaphoreProvider backend)
    {
        return BuildHost(services =>
        {
            services.AddKeyedSemaphore("a", _ => backend, OnDemand);
            services.AddKeyedSemaphore("b", _ => backend, OnDemand);
        });
    }

    private sealed class MigrationJob([FromKeyedServices("data-migration")] ISemaphoreService semaphore)
    {
        public ISemaphoreService Semaphore { get; } = semaphore;
    }
}
