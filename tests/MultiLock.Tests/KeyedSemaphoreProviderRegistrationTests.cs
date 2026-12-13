using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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
/// Tests that each provider's AddKeyed...Semaphore methods register a keyed provider
/// that is built from the provider options with the semaphore's name.
/// None of these tests connects to the backend.
/// </summary>
public class KeyedSemaphoreProviderRegistrationTests
{
    [Fact]
    public async Task AddKeyedAzureBlobStorageSemaphore_ShouldRegisterNamedProviderOptions()
    {
        const string connectionString = "UseDevelopmentStorage=true";
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddKeyedAzureBlobStorageSemaphore("a", connectionString);
        services.AddKeyedAzureBlobStorageSemaphore("b", connectionString, "container-b");
        services.AddKeyedAzureBlobStorageSemaphore("c", options =>
        {
            options.ConnectionString = connectionString;
            options.ContainerName = "container-c";
        });

        await using ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<AzureBlobStorageSemaphoreOptions> options =
            provider.GetRequiredService<IOptionsMonitor<AzureBlobStorageSemaphoreOptions>>();

        options.Get("a").ConnectionString.ShouldBe(connectionString);
        options.Get("a").ContainerName.ShouldBe(new AzureBlobStorageSemaphoreOptions().ContainerName);
        options.Get("b").ContainerName.ShouldBe("container-b");
        options.Get("c").ContainerName.ShouldBe("container-c");
        ShouldHaveKeyedSemaphores<AzureBlobStorageSemaphoreProvider>(provider, "a", "b", "c");
    }

    [Fact]
    public async Task AddKeyedConsulSemaphore_ShouldRegisterNamedProviderOptions()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddKeyedConsulSemaphore("a", "http://consul-a:8500");
        services.AddKeyedConsulSemaphore("b", "http://consul-b:8500", "token-b");
        services.AddKeyedConsulSemaphore("c", options => options.Address = "http://consul-c:8500");

        await using ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<ConsulSemaphoreOptions> options = provider.GetRequiredService<IOptionsMonitor<ConsulSemaphoreOptions>>();

        options.Get("a").Address.ShouldBe("http://consul-a:8500");
        options.Get("a").Token.ShouldBeNull();
        options.Get("b").Address.ShouldBe("http://consul-b:8500");
        options.Get("b").Token.ShouldBe("token-b");
        options.Get("c").Address.ShouldBe("http://consul-c:8500");
        ShouldHaveKeyedSemaphores<ConsulSemaphoreProvider>(provider, "a", "b", "c");
    }

    [Fact]
    public async Task AddKeyedFileSystemSemaphore_ShouldRegisterNamedProviderOptions()
    {
        // The provider does not touch the directories until it is used.
        string root = Path.Combine(Path.GetTempPath(), "multilock-keyed-semaphore-" + Guid.NewGuid().ToString("N"));
        string directoryA = Path.Combine(root, "a");
        string directoryB = Path.Combine(root, "b");
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddKeyedFileSystemSemaphore("a", directoryA);
        services.AddKeyedFileSystemSemaphore("b", options => options.DirectoryPath = directoryB);

        await using ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<FileSystemSemaphoreOptions> options = provider.GetRequiredService<IOptionsMonitor<FileSystemSemaphoreOptions>>();

        options.Get("a").DirectoryPath.ShouldBe(directoryA);
        options.Get("b").DirectoryPath.ShouldBe(directoryB);
        ShouldHaveKeyedSemaphores<FileSystemSemaphoreProvider>(provider, "a", "b");
    }

    [Fact]
    public async Task AddKeyedInMemorySemaphore_ShouldRegisterKeyedProviders()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddKeyedInMemorySemaphore("a");
        services.AddKeyedInMemorySemaphore("b", options => options.MaxCount = 4);

        await using ServiceProvider provider = services.BuildServiceProvider();

        provider.GetRequiredService<IOptionsMonitor<SemaphoreOptions>>().Get("b").MaxCount.ShouldBe(4);
        ShouldHaveKeyedSemaphores<InMemorySemaphoreProvider>(provider, "a", "b");
    }

    [Fact]
    public async Task AddKeyedPostgreSqlSemaphore_ShouldRegisterNamedProviderOptions()
    {
        const string connectionString = "Host=localhost;Database=test;Username=test;Password=test";
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddKeyedPostgreSqlSemaphore("a", connectionString);
        services.AddKeyedPostgreSqlSemaphore("b", connectionString, "table_b");
        services.AddKeyedPostgreSqlSemaphore("c", connectionString, "table_c", "schema_c");
        services.AddKeyedPostgreSqlSemaphore("d", options => options.ConnectionString = connectionString);

        await using ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<PostgreSqlSemaphoreOptions> options =
            provider.GetRequiredService<IOptionsMonitor<PostgreSqlSemaphoreOptions>>();

        options.Get("a").ConnectionString.ShouldBe(connectionString);
        options.Get("a").TableName.ShouldBe(new PostgreSqlSemaphoreOptions().TableName);
        options.Get("b").TableName.ShouldBe("table_b");
        options.Get("b").SchemaName.ShouldBe("public");
        options.Get("c").TableName.ShouldBe("table_c");
        options.Get("c").SchemaName.ShouldBe("schema_c");
        options.Get("d").ConnectionString.ShouldBe(connectionString);
        ShouldHaveKeyedSemaphores<PostgreSqlSemaphoreProvider>(provider, "a", "b", "c", "d");
    }

    [Fact]
    public async Task AddKeyedRedisSemaphore_ShouldRegisterNamedProviderOptions()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddKeyedRedisSemaphore("a", "redis-a:6379");
        services.AddKeyedRedisSemaphore("b", "redis-b:6379", 3);
        services.AddKeyedRedisSemaphore("c", options => options.ConnectionString = "redis-c:6379");

        await using ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<RedisSemaphoreOptions> options = provider.GetRequiredService<IOptionsMonitor<RedisSemaphoreOptions>>();

        options.Get("a").ConnectionString.ShouldBe("redis-a:6379");
        options.Get("a").Database.ShouldBe(0);
        options.Get("b").ConnectionString.ShouldBe("redis-b:6379");
        options.Get("b").Database.ShouldBe(3);
        options.Get("c").ConnectionString.ShouldBe("redis-c:6379");
        ShouldHaveKeyedSemaphores<RedisSemaphoreProvider>(provider, "a", "b", "c");
    }

    [Fact]
    public async Task AddKeyedSqlServerSemaphore_ShouldRegisterNamedProviderOptions()
    {
        const string connectionString = "Server=localhost;Database=test;User Id=test;Password=test;TrustServerCertificate=true";
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddKeyedSqlServerSemaphore("a", connectionString);
        services.AddKeyedSqlServerSemaphore("b", options =>
        {
            options.ConnectionString = connectionString;
            options.TableName = "TableB";
        });

        await using ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<SqlServerSemaphoreOptions> options =
            provider.GetRequiredService<IOptionsMonitor<SqlServerSemaphoreOptions>>();

        options.Get("a").ConnectionString.ShouldBe(connectionString);
        options.Get("a").TableName.ShouldBe(new SqlServerSemaphoreOptions().TableName);
        options.Get("b").TableName.ShouldBe("TableB");
        ShouldHaveKeyedSemaphores<SqlServerSemaphoreProvider>(provider, "a", "b");
    }

    [Fact]
    public async Task AddKeyedZooKeeperSemaphore_ShouldRegisterNamedProviderOptions()
    {
        // An address where nothing listens: the provider does not connect until it is used.
        const string connectionString = "localhost:1111";
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddKeyedZooKeeperSemaphore("a", connectionString);
        services.AddKeyedZooKeeperSemaphore("b", connectionString, "/root-b");
        services.AddKeyedZooKeeperSemaphore("c", connectionString, "/root-c", TimeSpan.FromSeconds(12));
        services.AddKeyedZooKeeperSemaphore("d", options => options.ConnectionString = connectionString);

        await using ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<ZooKeeperSemaphoreOptions> options =
            provider.GetRequiredService<IOptionsMonitor<ZooKeeperSemaphoreOptions>>();

        options.Get("a").ConnectionString.ShouldBe(connectionString);
        options.Get("a").RootPath.ShouldBe(new ZooKeeperSemaphoreOptions().RootPath);
        options.Get("b").RootPath.ShouldBe("/root-b");
        options.Get("c").RootPath.ShouldBe("/root-c");
        options.Get("c").SessionTimeout.ShouldBe(TimeSpan.FromSeconds(12));
        options.Get("d").ConnectionString.ShouldBe(connectionString);
        ShouldHaveKeyedSemaphores<ZooKeeperSemaphoreProvider>(provider, "a", "b", "c", "d");
    }

    [Fact]
    public void AddKeyedProviderSemaphore_ShouldPassTheSemaphoreOptions()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddKeyedRedisSemaphore("a", "redis-a:6379", options => options.MaxCount = 5);
        services.AddKeyedSqlServerSemaphore("b", "Server=localhost", options => options.AutoStart = false);

        using ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<SemaphoreOptions> options = provider.GetRequiredService<IOptionsMonitor<SemaphoreOptions>>();

        options.Get("a").MaxCount.ShouldBe(5);
        options.Get("a").AutoStart.ShouldBeTrue();
        options.Get("b").MaxCount.ShouldBe(1);
        options.Get("b").AutoStart.ShouldBeFalse();
    }

    [Fact]
    public void AddKeyedProviderSemaphore_ShouldNotUseUnkeyedProviderOptions()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddRedisSemaphore("redis-unkeyed:6379", 9, options => options.SemaphoreName = "unkeyed");
        services.AddKeyedRedisSemaphore("a", "redis-a:6379");

        using ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<RedisSemaphoreOptions> options = provider.GetRequiredService<IOptionsMonitor<RedisSemaphoreOptions>>();

        options.CurrentValue.ConnectionString.ShouldBe("redis-unkeyed:6379");
        options.CurrentValue.Database.ShouldBe(9);
        options.Get("a").ConnectionString.ShouldBe("redis-a:6379");
        options.Get("a").Database.ShouldBe(0);
        provider.GetRequiredService<ISemaphoreProvider>().ShouldNotBeSameAs(provider.GetRequiredKeyedService<ISemaphoreProvider>("a"));
    }

    [Fact]
    public void AddKeyedProviderSemaphore_WithDuplicateName_ShouldThrowInvalidOperationException()
    {
        var services = new ServiceCollection();
        services.AddKeyedRedisSemaphore("a", "redis-a:6379");

        // The name is unique for all providers, not for each provider.
        Should.Throw<InvalidOperationException>(() => services.AddKeyedRedisSemaphore("a", "redis-b:6379"));
        Should.Throw<InvalidOperationException>(() => services.AddKeyedPostgreSqlSemaphore("a", "Host=localhost"));
    }

    [Fact]
    public void AddKeyedProviderSemaphore_WithNullConfigureOptions_ShouldThrowArgumentNullException()
    {
        var services = new ServiceCollection();

        Should.Throw<ArgumentNullException>(() =>
            services.AddKeyedAzureBlobStorageSemaphore("a", (Action<AzureBlobStorageSemaphoreOptions>)null!))
            .ParamName.ShouldBe("configureOptions");
        Should.Throw<ArgumentNullException>(() =>
            services.AddKeyedConsulSemaphore("a", (Action<ConsulSemaphoreOptions>)null!))
            .ParamName.ShouldBe("configureOptions");
        Should.Throw<ArgumentNullException>(() =>
            services.AddKeyedFileSystemSemaphore("a", (Action<FileSystemSemaphoreOptions>)null!))
            .ParamName.ShouldBe("configureOptions");
        Should.Throw<ArgumentNullException>(() =>
            services.AddKeyedPostgreSqlSemaphore("a", (Action<PostgreSqlSemaphoreOptions>)null!))
            .ParamName.ShouldBe("configureOptions");
        Should.Throw<ArgumentNullException>(() =>
            services.AddKeyedRedisSemaphore("a", (Action<RedisSemaphoreOptions>)null!))
            .ParamName.ShouldBe("configureOptions");
        Should.Throw<ArgumentNullException>(() =>
            services.AddKeyedSqlServerSemaphore("a", (Action<SqlServerSemaphoreOptions>)null!))
            .ParamName.ShouldBe("configureOptions");
        Should.Throw<ArgumentNullException>(() =>
            services.AddKeyedZooKeeperSemaphore("a", (Action<ZooKeeperSemaphoreOptions>)null!))
            .ParamName.ShouldBe("configureOptions");
        services.ShouldBeEmpty();
    }

    private static void ShouldHaveKeyedSemaphores<TProvider>(IServiceProvider provider, params string[] names)
    {
        var providers = new HashSet<ISemaphoreProvider>(ReferenceEqualityComparer.Instance);
        var semaphores = new HashSet<ISemaphoreService>(ReferenceEqualityComparer.Instance);
        IOptionsMonitor<SemaphoreOptions> semaphoreOptions = provider.GetRequiredService<IOptionsMonitor<SemaphoreOptions>>();

        foreach (string name in names)
        {
            ISemaphoreProvider keyedProvider = provider.GetRequiredKeyedService<ISemaphoreProvider>(name);
            keyedProvider.ShouldBeOfType<TProvider>();
            providers.Add(keyedProvider).ShouldBeTrue($"Semaphore '{name}' should have its own provider instance.");

            ISemaphoreService semaphore = provider.GetRequiredKeyedService<ISemaphoreService>(name);
            semaphores.Add(semaphore).ShouldBeTrue($"Semaphore '{name}' should have its own service instance.");
            semaphoreOptions.Get(name).SemaphoreName.ShouldBe(name);
        }

        provider.GetServices<IHostedService>().Count(service => service is ISemaphoreService).ShouldBe(names.Length);
        provider.GetService<ISemaphoreService>().ShouldBeNull();
    }
}
