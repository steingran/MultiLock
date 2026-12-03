using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MultiLock.AzureBlobStorage;
using MultiLock.Consul;
using MultiLock.PostgreSQL;
using MultiLock.Redis;
using MultiLock.SqlServer;
using MultiLock.ZooKeeper;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

/// <summary>
/// Tests that each provider's AddKeyed...LeaderElection methods register a keyed provider
/// that is built from the provider options with the election's name.
/// None of these tests connects to the backend.
/// </summary>
public class KeyedProviderRegistrationTests
{
    [Fact]
    public async Task AddKeyedAzureBlobStorageLeaderElection_ShouldRegisterNamedProviderOptions()
    {
        const string connectionString = "UseDevelopmentStorage=true";
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddKeyedAzureBlobStorageLeaderElection("a", connectionString);
        services.AddKeyedAzureBlobStorageLeaderElection("b", connectionString, "container-b");
        services.AddKeyedAzureBlobStorageLeaderElection("c", options =>
        {
            options.ConnectionString = connectionString;
            options.ContainerName = "container-c";
        });

        await using ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<AzureBlobStorageLeaderElectionOptions> options =
            provider.GetRequiredService<IOptionsMonitor<AzureBlobStorageLeaderElectionOptions>>();

        options.Get("a").ConnectionString.ShouldBe(connectionString);
        options.Get("a").ContainerName.ShouldBe(new AzureBlobStorageLeaderElectionOptions().ContainerName);
        options.Get("b").ContainerName.ShouldBe("container-b");
        options.Get("c").ContainerName.ShouldBe("container-c");
        ShouldHaveKeyedElections<AzureBlobStorageLeaderElectionProvider>(provider, "a", "b", "c");
    }

    [Fact]
    public async Task AddKeyedConsulLeaderElection_ShouldRegisterNamedProviderOptions()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddKeyedConsulLeaderElection("a", "http://consul-a:8500");
        services.AddKeyedConsulLeaderElection("b", "http://consul-b:8500", "token-b");
        services.AddKeyedConsulLeaderElection("c", options => options.Address = "http://consul-c:8500");

        await using ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<ConsulLeaderElectionOptions> options = provider.GetRequiredService<IOptionsMonitor<ConsulLeaderElectionOptions>>();

        options.Get("a").Address.ShouldBe("http://consul-a:8500");
        options.Get("a").Token.ShouldBeNull();
        options.Get("b").Address.ShouldBe("http://consul-b:8500");
        options.Get("b").Token.ShouldBe("token-b");
        options.Get("c").Address.ShouldBe("http://consul-c:8500");
        ShouldHaveKeyedElections<ConsulLeaderElectionProvider>(provider, "a", "b", "c");
    }

    [Fact]
    public async Task AddKeyedPostgreSqlLeaderElection_ShouldRegisterNamedProviderOptions()
    {
        const string connectionString = "Host=localhost;Database=test;Username=test;Password=test";
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddKeyedPostgreSqlLeaderElection("a", connectionString);
        services.AddKeyedPostgreSqlLeaderElection("b", connectionString, "table_b");
        services.AddKeyedPostgreSqlLeaderElection("c", connectionString, "table_c", "schema_c");
        services.AddKeyedPostgreSqlLeaderElection("d", options => options.ConnectionString = connectionString);

        await using ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<PostgreSqlLeaderElectionOptions> options =
            provider.GetRequiredService<IOptionsMonitor<PostgreSqlLeaderElectionOptions>>();

        options.Get("a").ConnectionString.ShouldBe(connectionString);
        options.Get("a").TableName.ShouldBe(new PostgreSqlLeaderElectionOptions().TableName);
        options.Get("b").TableName.ShouldBe("table_b");
        options.Get("b").SchemaName.ShouldBe("public");
        options.Get("c").TableName.ShouldBe("table_c");
        options.Get("c").SchemaName.ShouldBe("schema_c");
        options.Get("d").ConnectionString.ShouldBe(connectionString);
        ShouldHaveKeyedElections<PostgreSqlLeaderElectionProvider>(provider, "a", "b", "c", "d");
    }

    [Fact]
    public async Task AddKeyedRedisLeaderElection_ShouldRegisterNamedProviderOptions()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddKeyedRedisLeaderElection("a", "redis-a:6379");
        services.AddKeyedRedisLeaderElection("b", "redis-b:6379", 3);
        services.AddKeyedRedisLeaderElection("c", options => options.ConnectionString = "redis-c:6379");

        await using ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<RedisLeaderElectionOptions> options = provider.GetRequiredService<IOptionsMonitor<RedisLeaderElectionOptions>>();

        options.Get("a").ConnectionString.ShouldBe("redis-a:6379");
        options.Get("a").Database.ShouldBe(0);
        options.Get("b").ConnectionString.ShouldBe("redis-b:6379");
        options.Get("b").Database.ShouldBe(3);
        options.Get("c").ConnectionString.ShouldBe("redis-c:6379");
        ShouldHaveKeyedElections<RedisLeaderElectionProvider>(provider, "a", "b", "c");
    }

    [Fact]
    public async Task AddKeyedSqlServerLeaderElection_ShouldRegisterNamedProviderOptions()
    {
        const string connectionString = "Server=localhost;Database=test;User Id=test;Password=test;TrustServerCertificate=true";
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddKeyedSqlServerLeaderElection("a", connectionString);
        services.AddKeyedSqlServerLeaderElection("b", options =>
        {
            options.ConnectionString = connectionString;
            options.TableName = "TableB";
        });

        await using ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<SqlServerLeaderElectionOptions> options =
            provider.GetRequiredService<IOptionsMonitor<SqlServerLeaderElectionOptions>>();

        options.Get("a").ConnectionString.ShouldBe(connectionString);
        options.Get("a").TableName.ShouldBe(new SqlServerLeaderElectionOptions().TableName);
        options.Get("b").TableName.ShouldBe("TableB");
        ShouldHaveKeyedElections<SqlServerLeaderElectionProvider>(provider, "a", "b");
    }

    [Fact]
    public async Task AddKeyedZooKeeperLeaderElection_ShouldRegisterNamedProviderOptions()
    {
        // An address where nothing listens: the provider does not connect until it is used.
        const string connectionString = "localhost:1111";
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddKeyedZooKeeperLeaderElection("a", connectionString);
        services.AddKeyedZooKeeperLeaderElection("b", connectionString, "/root-b");
        services.AddKeyedZooKeeperLeaderElection("c", connectionString, "/root-c", TimeSpan.FromSeconds(12));
        services.AddKeyedZooKeeperLeaderElection("d", options => options.ConnectionString = connectionString);

        await using ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<ZooKeeperLeaderElectionOptions> options =
            provider.GetRequiredService<IOptionsMonitor<ZooKeeperLeaderElectionOptions>>();

        options.Get("a").ConnectionString.ShouldBe(connectionString);
        options.Get("a").RootPath.ShouldBe(new ZooKeeperLeaderElectionOptions().RootPath);
        options.Get("b").RootPath.ShouldBe("/root-b");
        options.Get("c").RootPath.ShouldBe("/root-c");
        options.Get("c").SessionTimeout.ShouldBe(TimeSpan.FromSeconds(12));
        options.Get("d").ConnectionString.ShouldBe(connectionString);
        ShouldHaveKeyedElections<ZooKeeperLeaderElectionProvider>(provider, "a", "b", "c", "d");
    }

    [Fact]
    public void AddKeyedProviderLeaderElection_WithNullConfigureOptions_ShouldThrowArgumentNullException()
    {
        var services = new ServiceCollection();

        Should.Throw<ArgumentNullException>(() =>
            services.AddKeyedRedisLeaderElection("a", (Action<RedisLeaderElectionOptions>)null!))
            .ParamName.ShouldBe("configureOptions");
        services.ShouldBeEmpty();
    }

    private static void ShouldHaveKeyedElections<TProvider>(IServiceProvider provider, params string[] names)
    {
        var providers = new HashSet<ILeaderElectionProvider>(ReferenceEqualityComparer.Instance);
        IOptionsMonitor<LeaderElectionOptions> electionOptions = provider.GetRequiredService<IOptionsMonitor<LeaderElectionOptions>>();

        foreach (string name in names)
        {
            ILeaderElectionProvider keyedProvider = provider.GetRequiredKeyedService<ILeaderElectionProvider>(name);
            keyedProvider.ShouldBeOfType<TProvider>();
            providers.Add(keyedProvider).ShouldBeTrue($"Election '{name}' should have its own provider instance.");

            provider.GetRequiredKeyedService<ILeaderElectionService>(name).ShouldNotBeNull();
            electionOptions.Get(name).ElectionGroup.ShouldBe(name);
        }

        provider.GetService<ILeaderElectionService>().ShouldBeNull();
    }
}
