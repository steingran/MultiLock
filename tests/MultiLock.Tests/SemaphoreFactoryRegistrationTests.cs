using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MultiLock.AzureBlobStorage;
using MultiLock.Consul;
using MultiLock.FileSystem;
using MultiLock.InMemory;
using MultiLock.PostgreSQL;
using MultiLock.Redis;
using MultiLock.SqlServer;
using MultiLock.ZooKeeper;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

/// <summary>
/// Tests for the dependency injection registration of semaphore factories.
/// </summary>
public class SemaphoreFactoryRegistrationTests
{
    [Fact]
    public async Task AddInMemorySemaphoreFactory_ShouldRegisterAKeyedSingleton()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInMemorySemaphoreFactory("orders", options => options.MaxCount = 2);
        await using ServiceProvider serviceProvider = services.BuildServiceProvider();

        ISemaphoreFactory factory = serviceProvider.GetRequiredKeyedService<ISemaphoreFactory>("orders");

        factory.ShouldBeOfType<SemaphoreFactory>();
        factory.ShouldBeSameAs(serviceProvider.GetRequiredKeyedService<ISemaphoreFactory>("orders"));
        factory.Name.ShouldBe("orders");
        factory.MaxCount.ShouldBe(2);
        serviceProvider.GetRequiredService<IOptionsMonitor<SemaphoreFactoryOptions>>().Get("orders").MaxCount.ShouldBe(2);
    }

    [Fact]
    public async Task AddSemaphoreFactory_ShouldBeUsableFromAScopedService()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInMemorySemaphoreFactory("orders");
        services.AddScoped<OrderHandler>();
        await using ServiceProvider serviceProvider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        await using AsyncServiceScope scope1 = serviceProvider.CreateAsyncScope();
        await using AsyncServiceScope scope2 = serviceProvider.CreateAsyncScope();
        OrderHandler handler1 = scope1.ServiceProvider.GetRequiredService<OrderHandler>();
        OrderHandler handler2 = scope2.ServiceProvider.GetRequiredService<OrderHandler>();

        // Two scopes (two requests) share the factory, and so they share the lock of each key.
        await using SemaphoreLease? lease = await handler1.Factory.TryAcquireAsync("order:1");
        lease.ShouldNotBeNull();
        (await handler2.Factory.TryAcquireAsync("order:1")).ShouldBeNull();
    }

    [Fact]
    public void AddSemaphoreFactory_ShouldNotRegisterAHostedService()
    {
        var services = new ServiceCollection();
        services.AddInMemorySemaphoreFactory("orders");

        services.ShouldNotContain(descriptor => descriptor.ServiceType == typeof(IHostedService));
    }

    [Fact]
    public void AddSemaphoreFactory_SameNameTwice_ShouldThrow()
    {
        var services = new ServiceCollection();
        services.AddInMemorySemaphoreFactory("orders");

        Should.Throw<InvalidOperationException>(() => services.AddInMemorySemaphoreFactory("orders"));
    }

    [Theory]
    [InlineData("orders.v2")]
    [InlineData("order:locks")]
    [InlineData("Orders")]
    [InlineData("con")]
    [InlineData("")]
    public void AddSemaphoreFactory_InvalidName_ShouldThrow(string name)
    {
        var services = new ServiceCollection();

        Should.Throw<ArgumentException>(() => services.AddInMemorySemaphoreFactory(name));
    }

    [Fact]
    public async Task AddSemaphoreFactory_TwoFactories_ShouldBeIndependent()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInMemorySemaphoreFactory("orders");
        services.AddInMemorySemaphoreFactory("invoices", options => options.MaxCount = 5);
        await using ServiceProvider serviceProvider = services.BuildServiceProvider();

        ISemaphoreFactory orders = serviceProvider.GetRequiredKeyedService<ISemaphoreFactory>("orders");
        ISemaphoreFactory invoices = serviceProvider.GetRequiredKeyedService<ISemaphoreFactory>("invoices");

        orders.ShouldNotBeSameAs(invoices);
        orders.MaxCount.ShouldBe(1);
        invoices.MaxCount.ShouldBe(5);
    }

    [Fact]
    public async Task AddSemaphoreFactory_AndNamedSemaphoreWithTheSameName_ShouldNotShareServicesOrProviders()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddKeyedInMemorySemaphore("orders", options => options.AutoStart = false);
        services.AddInMemorySemaphoreFactory("orders");
        await using ServiceProvider serviceProvider = services.BuildServiceProvider();

        ISemaphoreService semaphore = serviceProvider.GetRequiredKeyedService<ISemaphoreService>("orders");
        ISemaphoreFactory factory = serviceProvider.GetRequiredKeyedService<ISemaphoreFactory>("orders");

        semaphore.SemaphoreName.ShouldBe("orders");
        factory.GetSemaphoreName("1").ShouldBe("orders.1");
        services.Count(d => d.ServiceType == typeof(ISemaphoreProvider) && d.IsKeyedService).ShouldBe(2);
    }

    [Fact]
    public async Task DisposingTheContainer_ShouldReleaseOpenLeasesBeforeTheProviderIsDisposed()
    {
        var backend = new InMemorySemaphoreProvider(NullLogger<InMemorySemaphoreProvider>.Instance);
        var tracking = new TrackingProvider(backend);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSemaphoreFactory("orders", _ => tracking);
        ServiceProvider serviceProvider = services.BuildServiceProvider();
        ISemaphoreFactory factory = serviceProvider.GetRequiredKeyedService<ISemaphoreFactory>("orders");
        SemaphoreLease lease = (await factory.TryAcquireAsync("order:1")).ShouldNotBeNull();

        await serviceProvider.DisposeAsync();

        lease.IsDisposed.ShouldBeTrue();
        tracking.ReleasedBeforeDispose.ShouldBeTrue();
        tracking.IsDisposed.ShouldBeTrue();
        (await backend.IsHoldingAsync(lease.SemaphoreName, lease.HolderId)).ShouldBeFalse();
        backend.Dispose();
    }

    [Fact]
    public async Task AddSemaphoreFactory_FactoryNameOverriddenInOptions_ShouldUseTheOverride()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInMemorySemaphoreFactory("orders-v2", options => options.Name = "orders");
        await using ServiceProvider serviceProvider = services.BuildServiceProvider();

        ISemaphoreFactory factory = serviceProvider.GetRequiredKeyedService<ISemaphoreFactory>("orders-v2");

        factory.Name.ShouldBe("orders");
        factory.GetSemaphoreName("1").ShouldBe("orders.1");
    }

    [Fact]
    public void ProviderMethods_ShouldEachRegisterAFactoryWithItsOwnProviderOptions()
    {
        var services = new ServiceCollection();

        services.AddRedisSemaphoreFactory("redis", "localhost:6379");
        services.AddPostgreSqlSemaphoreFactory("postgres", "Host=localhost");
        services.AddSqlServerSemaphoreFactory("sqlserver", "Server=localhost");
        services.AddAzureBlobStorageSemaphoreFactory("azure", "UseDevelopmentStorage=true");
        services.AddConsulSemaphoreFactory("consul", "http://localhost:8500");
        services.AddZooKeeperSemaphoreFactory("zookeeper", "localhost:2181");
        services.AddFileSystemSemaphoreFactory("filesystem", "/tmp/locks");
        services.AddInMemorySemaphoreFactory("inmemory");

        string[] names = ["redis", "postgres", "sqlserver", "azure", "consul", "zookeeper", "filesystem", "inmemory"];
        foreach (string name in names)
            services.ShouldContain(d => d.ServiceType == typeof(ISemaphoreFactory) && Equals(d.ServiceKey, name));

        // Resolve only the options: resolving a provider would connect to its store.
        using ServiceProvider serviceProvider = services.BuildServiceProvider();
        serviceProvider.GetRequiredService<IOptionsMonitor<RedisSemaphoreOptions>>()
            .Get("MultiLock.SemaphoreFactory.redis").ConnectionString.ShouldBe("localhost:6379");
        serviceProvider.GetRequiredService<IOptionsMonitor<ConsulSemaphoreOptions>>()
            .Get("MultiLock.SemaphoreFactory.consul").Address.ShouldBe("http://localhost:8500");
        serviceProvider.GetRequiredService<IOptionsMonitor<FileSystemSemaphoreOptions>>()
            .Get("MultiLock.SemaphoreFactory.filesystem").DirectoryPath.ShouldBe("/tmp/locks");
    }

    [Fact]
    public void ProviderMethods_FactoryAndNamedSemaphoreWithTheSameName_ShouldNotShareProviderOptions()
    {
        var services = new ServiceCollection();
        services.AddKeyedRedisSemaphore("orders", "semaphore-redis:6379");
        services.AddRedisSemaphoreFactory("orders", "factory-redis:6379");
        using ServiceProvider serviceProvider = services.BuildServiceProvider();

        IOptionsMonitor<RedisSemaphoreOptions> monitor = serviceProvider.GetRequiredService<IOptionsMonitor<RedisSemaphoreOptions>>();

        monitor.Get("orders").ConnectionString.ShouldBe("semaphore-redis:6379");
        monitor.Get("MultiLock.SemaphoreFactory.orders").ConnectionString.ShouldBe("factory-redis:6379");
    }

    [Fact]
    public async Task FileSystemSemaphoreFactory_ShouldLockRuntimeKeys()
    {
        string directory = Path.Combine(Path.GetTempPath(), "multilock-factory-" + Guid.NewGuid().ToString("N"));
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddFileSystemSemaphoreFactory("orders", directory);
            await using ServiceProvider serviceProvider = services.BuildServiceProvider();
            ISemaphoreFactory factory = serviceProvider.GetRequiredKeyedService<ISemaphoreFactory>("orders");

            await using SemaphoreLease? lease = await factory.TryAcquireAsync("order:123");

            lease.ShouldNotBeNull();
            (await factory.TryAcquireAsync("order:123")).ShouldBeNull();
            Directory.Exists(Path.Combine(directory, "orders.order.3a123")).ShouldBeTrue();
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class OrderHandler([FromKeyedServices("orders")] ISemaphoreFactory factory)
    {
        public ISemaphoreFactory Factory { get; } = factory;
    }

    /// <summary>
    /// Forwards to another provider and records whether a release came before the provider was disposed.
    /// </summary>
    private sealed class TrackingProvider(ISemaphoreProvider inner) : ISemaphoreProvider
    {
        public bool IsDisposed { get; private set; }

        public bool ReleasedBeforeDispose { get; private set; }

        public Task<bool> TryAcquireAsync(string semaphoreName, string holderId, int maxCount,
            IReadOnlyDictionary<string, string> metadata, TimeSpan slotTimeout, CancellationToken cancellationToken = default) =>
            inner.TryAcquireAsync(semaphoreName, holderId, maxCount, metadata, slotTimeout, cancellationToken);

        public Task ReleaseAsync(string semaphoreName, string holderId, CancellationToken cancellationToken = default)
        {
            if (!IsDisposed)
                ReleasedBeforeDispose = true;
            return inner.ReleaseAsync(semaphoreName, holderId, cancellationToken);
        }

        public Task<bool> UpdateHeartbeatAsync(string semaphoreName, string holderId,
            IReadOnlyDictionary<string, string> metadata, CancellationToken cancellationToken = default) =>
            inner.UpdateHeartbeatAsync(semaphoreName, holderId, metadata, cancellationToken);

        public Task<int> GetCurrentCountAsync(string semaphoreName, TimeSpan slotTimeout, CancellationToken cancellationToken = default) =>
            inner.GetCurrentCountAsync(semaphoreName, slotTimeout, cancellationToken);

        public Task<IReadOnlyList<SemaphoreHolder>> GetHoldersAsync(string semaphoreName, CancellationToken cancellationToken = default) =>
            inner.GetHoldersAsync(semaphoreName, cancellationToken);

        public Task<bool> IsHoldingAsync(string semaphoreName, string holderId, CancellationToken cancellationToken = default) =>
            inner.IsHoldingAsync(semaphoreName, holderId, cancellationToken);

        public Task<bool> HealthCheckAsync(CancellationToken cancellationToken = default) => inner.HealthCheckAsync(cancellationToken);

        public void Dispose() => IsDisposed = true;
    }
}
