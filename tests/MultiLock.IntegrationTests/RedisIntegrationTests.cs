using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiLock.Redis;
using MultiLock.Tests;
using Shouldly;
using StackExchange.Redis;
using Xunit;

namespace MultiLock.IntegrationTests;

[Collection("Redis")]
public class RedisIntegrationTests : IAsyncLifetime
{
    private readonly ILogger<RedisLeaderElectionProvider> logger;
    private readonly string keyPrefix;
    private IHost? host1;
    private IHost? host2;

    public RedisIntegrationTests()
    {
        ILoggerFactory loggerFactory = LoggerFactory.Create(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Warning));
        logger = loggerFactory.CreateLogger<RedisLeaderElectionProvider>();
        keyPrefix = $"test-leader-election-{Guid.NewGuid():N}";
    }

    public async Task InitializeAsync()
    {
        // Wait for Redis to be ready
        await TestHelpers.WaitForConditionAsync(
            IsRedisAvailableAsync,
            TimeSpan.FromSeconds(10),
            CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        if (host1 != null)
        {
            await host1.StopAsync();
            host1.Dispose();
        }

        if (host2 != null)
        {
            await host2.StopAsync();
            host2.Dispose();
        }
    }

    [Fact]
    public async Task HealthCheck_WithRedis_ShouldReturnTrue()
    {
        // Arrange
        if (!await IsRedisAvailableAsync())
            Assert.Fail("Redis is not available");

        var options = new RedisLeaderElectionOptions
        {
            ConnectionString = "localhost:6379",
            KeyPrefix = keyPrefix,
            Database = 0
        };

        using var provider = new RedisLeaderElectionProvider(
            Options.Create(options),
            logger);

        // Act
        bool isHealthy = await provider.HealthCheckAsync();

        // Assert
        isHealthy.ShouldBeTrue();
    }

    [Fact]
    public async Task TryAcquireLeadership_WithRedis_ShouldSucceed()
    {
        // Arrange
        if (!await IsRedisAvailableAsync())
            Assert.Fail("Redis is not available");

        var options = new RedisLeaderElectionOptions
        {
            ConnectionString = "localhost:6379",
            KeyPrefix = keyPrefix,
            Database = 0
        };

        using var provider = new RedisLeaderElectionProvider(
            Options.Create(options),
            logger);

        var metadata = new Dictionary<string, string> { { "key", "value" } };

        // Act
        bool acquired = await provider.TryAcquireLeadershipAsync(
            "test-group",
            "participant-1",
            metadata,
            TimeSpan.FromMinutes(5));

        // Assert
        acquired.ShouldBeTrue();

        // Verify leadership
        LeaderInfo? leaderInfo = await provider.GetCurrentLeaderAsync("test-group");
        leaderInfo.ShouldNotBeNull();
        leaderInfo.LeaderId.ShouldBe("participant-1");
        leaderInfo.Metadata["key"].ShouldBe("value");

        // Cleanup
        await provider.ReleaseLeadershipAsync("test-group", "participant-1");
    }

    [Fact]
    public async Task TryAcquireLeadership_WhenAlreadyAcquired_ShouldReturnFalse()
    {
        // Arrange
        if (!await IsRedisAvailableAsync())
            Assert.Fail("Redis is not available");

        var options = new RedisLeaderElectionOptions
        {
            ConnectionString = "localhost:6379",
            KeyPrefix = keyPrefix,
            Database = 0
        };

        using var provider1 = new RedisLeaderElectionProvider(
            Options.Create(options),
            logger);

        using var provider2 = new RedisLeaderElectionProvider(
            Options.Create(options),
            logger);

        var metadata = new Dictionary<string, string> { { "key", "value" } };

        // Act
        bool acquired1 = await provider1.TryAcquireLeadershipAsync(
            "test-group",
            "participant-1",
            metadata,
            TimeSpan.FromMinutes(5));

        bool acquired2 = await provider2.TryAcquireLeadershipAsync(
            "test-group",
            "participant-2",
            metadata,
            TimeSpan.FromMinutes(5));

        // Assert
        acquired1.ShouldBeTrue();
        acquired2.ShouldBeFalse();

        // Cleanup
        await provider1.ReleaseLeadershipAsync("test-group", "participant-1");
    }

    [Fact]
    public async Task ReleaseLeadership_ShouldAllowNewLeader()
    {
        // Arrange
        if (!await IsRedisAvailableAsync())
            Assert.Fail("Redis is not available");

        var options = new RedisLeaderElectionOptions
        {
            ConnectionString = "localhost:6379",
            KeyPrefix = keyPrefix,
            Database = 0
        };

        using var provider1 = new RedisLeaderElectionProvider(
            Options.Create(options),
            logger);

        using var provider2 = new RedisLeaderElectionProvider(
            Options.Create(options),
            logger);

        var metadata = new Dictionary<string, string> { { "key", "value" } };

        // Act
        bool acquired1 = await provider1.TryAcquireLeadershipAsync(
            "test-group",
            "participant-1",
            metadata,
            TimeSpan.FromMinutes(5));

        await provider1.ReleaseLeadershipAsync("test-group", "participant-1");

        bool acquired2 = await provider2.TryAcquireLeadershipAsync(
            "test-group",
            "participant-2",
            metadata,
            TimeSpan.FromMinutes(5));

        // Assert
        acquired1.ShouldBeTrue();
        acquired2.ShouldBeTrue();

        // Cleanup
        await provider2.ReleaseLeadershipAsync("test-group", "participant-2");
    }

    [Fact]
    public async Task UpdateHeartbeat_AsLeader_ShouldSucceed()
    {
        // Arrange
        if (!await IsRedisAvailableAsync())
            Assert.Fail("Redis is not available");

        var options = new RedisLeaderElectionOptions
        {
            ConnectionString = "localhost:6379",
            KeyPrefix = keyPrefix,
            Database = 0
        };

        using var provider = new RedisLeaderElectionProvider(
            Options.Create(options),
            logger);

        var metadata = new Dictionary<string, string> { { "key", "value" } };

        await provider.TryAcquireLeadershipAsync(
            "test-group",
            "participant-1",
            metadata,
            TimeSpan.FromMinutes(5));

        // Act
        bool updated = await provider.UpdateHeartbeatAsync(
            "test-group",
            "participant-1",
            metadata);

        // Assert
        updated.ShouldBeTrue();

        // Cleanup
        await provider.ReleaseLeadershipAsync("test-group", "participant-1");
    }

    [Fact]
    public async Task UpdateHeartbeat_AsNonLeader_ShouldReturnFalse()
    {
        // Arrange
        if (!await IsRedisAvailableAsync())
            Assert.Fail("Redis is not available");

        var options = new RedisLeaderElectionOptions
        {
            ConnectionString = "localhost:6379",
            KeyPrefix = keyPrefix,
            Database = 0
        };

        using var provider = new RedisLeaderElectionProvider(
            Options.Create(options),
            logger);

        var metadata = new Dictionary<string, string> { { "key", "value" } };

        // Act
        bool updated = await provider.UpdateHeartbeatAsync(
            "test-group",
            "participant-1",
            metadata);

        // Assert
        updated.ShouldBeFalse();
    }

    [Fact]
    public async Task IsLeader_ShouldReturnCorrectStatus()
    {
        // Arrange
        if (!await IsRedisAvailableAsync())
            Assert.Fail("Redis is not available");

        var options = new RedisLeaderElectionOptions
        {
            ConnectionString = "localhost:6379",
            KeyPrefix = keyPrefix,
            Database = 0
        };

        using var provider = new RedisLeaderElectionProvider(
            Options.Create(options),
            logger);

        var metadata = new Dictionary<string, string> { { "key", "value" } };

        // Act & Assert - Before acquiring leadership
        bool isLeaderBefore = await provider.IsLeaderAsync("test-group", "participant-1");
        isLeaderBefore.ShouldBeFalse();

        // Acquire leadership
        await provider.TryAcquireLeadershipAsync(
            "test-group",
            "participant-1",
            metadata,
            TimeSpan.FromMinutes(5));

        // Act & Assert - After acquiring leadership
        bool isLeaderAfter = await provider.IsLeaderAsync("test-group", "participant-1");
        isLeaderAfter.ShouldBeTrue();

        // Cleanup
        await provider.ReleaseLeadershipAsync("test-group", "participant-1");
    }

    [Fact]
    public async Task GetCurrentLeader_ShouldReturnLeaderInfo()
    {
        // Arrange
        if (!await IsRedisAvailableAsync())
            Assert.Fail("Redis is not available");

        var options = new RedisLeaderElectionOptions
        {
            ConnectionString = "localhost:6379",
            KeyPrefix = keyPrefix,
            Database = 0
        };

        using var provider = new RedisLeaderElectionProvider(
            Options.Create(options),
            logger);

        var metadata = new Dictionary<string, string> { { "test", "value" } };

        // Act
        bool acquired = await provider.TryAcquireLeadershipAsync(
            "test-group",
            "participant-1",
            metadata,
            TimeSpan.FromMinutes(5));

        LeaderInfo? leaderInfo = await provider.GetCurrentLeaderAsync("test-group");

        // Assert
        acquired.ShouldBeTrue();
        leaderInfo.ShouldNotBeNull();
        leaderInfo.LeaderId.ShouldBe("participant-1");
        leaderInfo.Metadata.ContainsKey("test").ShouldBeTrue();
        leaderInfo.Metadata["test"].ShouldBe("value");

        // Cleanup
        await provider.ReleaseLeadershipAsync("test-group", "participant-1");
    }

    [Fact]
    public async Task Redis_LeaderElection_ShouldWork()
    {
        // Arrange
        if (!await IsRedisAvailableAsync())
            Assert.Fail("Redis is not available");

        host1 = CreateHost("participant-1");
        host2 = CreateHost("participant-2");

        await host1.StartAsync();
        await host2.StartAsync();

        ILeaderElectionService leaderElection1 = host1.Services.GetRequiredService<ILeaderElectionService>();
        ILeaderElectionService leaderElection2 = host2.Services.GetRequiredService<ILeaderElectionService>();

        // Start the services - this will trigger the initial election process
        await leaderElection1.StartAsync();
        await leaderElection2.StartAsync();

        // Wait a bit for the initial election process to complete
        await Task.Delay(TimeSpan.FromSeconds(1));

        // Act & Assert
        // After StartAsync, one should be leader and the other should not
        bool isLeader1 = leaderElection1.IsLeader;
        bool isLeader2 = leaderElection2.IsLeader;

        // One should become leader, the other should not
        (isLeader1 != isLeader2).ShouldBeTrue("Exactly one participant should become leader");

        ILeaderElectionService leader = isLeader1 ? leaderElection1 : leaderElection2;
        ILeaderElectionService follower = isLeader1 ? leaderElection2 : leaderElection1;

        // Verify leadership status
        leader.IsLeader.ShouldBeTrue();
        follower.IsLeader.ShouldBeFalse();

        // Get current leader info
        LeaderInfo? leaderInfo = await leader.GetCurrentLeaderAsync();
        leaderInfo.ShouldNotBeNull();
        leaderInfo.LeaderId.ShouldBe(isLeader1 ? "participant-1" : "participant-2");

        // Release leadership
        await leader.ReleaseLeadershipAsync();

        // Verify leadership is released
        leader.IsLeader.ShouldBeFalse();

        // The other participant should be able to become leader now
        bool becameLeader = await follower.TryAcquireLeadershipAsync();
        becameLeader.ShouldBeTrue();
        follower.IsLeader.ShouldBeTrue();
    }

    [Fact]
    public async Task TryAcquireLeadership_WithShortLeaseDuration_ShouldExpireWithoutHeartbeat()
    {
        // Arrange
        if (!await IsRedisAvailableAsync())
            Assert.Fail("Redis is not available");

        var options = new RedisLeaderElectionOptions
        {
            ConnectionString = "localhost:6379",
            KeyPrefix = keyPrefix,
            Database = 0,
            LeaseDuration = TimeSpan.FromSeconds(2)
        };

        using var provider1 = new RedisLeaderElectionProvider(
            Options.Create(options),
            logger);

        using var provider2 = new RedisLeaderElectionProvider(
            Options.Create(options),
            logger);

        var metadata = new Dictionary<string, string>();

        // Act
        bool acquired1 = await provider1.TryAcquireLeadershipAsync(
            "test-group", "participant-1", metadata, TimeSpan.FromMinutes(5));

        // Immediately: participant-2 should NOT be able to acquire
        bool acquired2Immediate = await provider2.TryAcquireLeadershipAsync(
            "test-group", "participant-2", metadata, TimeSpan.FromMinutes(5));

        // Wait past the lease without any heartbeat
        await Task.Delay(TimeSpan.FromSeconds(3));

        // Now participant-2 should be able to acquire
        bool acquired2AfterExpiry = await provider2.TryAcquireLeadershipAsync(
            "test-group", "participant-2", metadata, TimeSpan.FromMinutes(5));

        // Assert
        acquired1.ShouldBeTrue();
        acquired2Immediate.ShouldBeFalse();
        acquired2AfterExpiry.ShouldBeTrue();

        // Cleanup
        await provider2.ReleaseLeadershipAsync("test-group", "participant-2");
    }

    [Fact]
    public async Task UpdateHeartbeat_ShouldSetTtlToLeaseDuration()
    {
        // Arrange
        if (!await IsRedisAvailableAsync())
            Assert.Fail("Redis is not available");

        var options = new RedisLeaderElectionOptions
        {
            ConnectionString = "localhost:6379",
            KeyPrefix = keyPrefix,
            Database = 0,
            LeaseDuration = TimeSpan.FromSeconds(45)
        };

        using var provider = new RedisLeaderElectionProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string>();

        // Act
        (await provider.TryAcquireLeadershipAsync("ttl-group", "participant-1", metadata, TimeSpan.FromSeconds(10))).ShouldBeTrue();
        (await provider.UpdateHeartbeatAsync("ttl-group", "participant-1", metadata)).ShouldBeTrue();

        await using ConnectionMultiplexer redis = await ConnectionMultiplexer.ConnectAsync("localhost:6379");
        TimeSpan? ttl = await redis.GetDatabase().KeyTimeToLiveAsync($"{keyPrefix}:ttl-group");

        // Assert
        ttl.ShouldNotBeNull();
        ttl.Value.ShouldBeGreaterThan(TimeSpan.FromSeconds(40));
        ttl.Value.ShouldBeLessThanOrEqualTo(TimeSpan.FromSeconds(45));

        // Cleanup
        await provider.ReleaseLeadershipAsync("ttl-group", "participant-1");
    }

    [Fact]
    public async Task KeyedElections_WithRedis_ShouldElectIndependently()
    {
        // Arrange
        if (!await IsRedisAvailableAsync())
            Assert.Fail("Redis is not available");

        host1 = CreateKeyedHost("participant-1");
        host2 = CreateKeyedHost("participant-2");

        ILeaderElectionService scheduler1 = host1.Services.GetRequiredKeyedService<ILeaderElectionService>("scheduler");
        ILeaderElectionService cleanup1 = host1.Services.GetRequiredKeyedService<ILeaderElectionService>("cleanup");
        ILeaderElectionService scheduler2 = host2.Services.GetRequiredKeyedService<ILeaderElectionService>("scheduler");
        ILeaderElectionService cleanup2 = host2.Services.GetRequiredKeyedService<ILeaderElectionService>("cleanup");

        // Act: host 1 starts first and leads both elections.
        await host1.StartAsync();
        await TestHelpers.WaitForConditionAsync(
            () => scheduler1.IsLeader && cleanup1.IsLeader,
            TimeSpan.FromSeconds(10),
            CancellationToken.None);

        await host2.StartAsync();

        // Host 1 leaves only the "cleanup" election.
        await cleanup1.StopAsync();

        // Assert: host 2 takes over "cleanup", and "scheduler" stays with host 1.
        await TestHelpers.WaitForConditionAsync(() => cleanup2.IsLeader, TimeSpan.FromSeconds(10), CancellationToken.None);
        scheduler1.IsLeader.ShouldBeTrue();
        scheduler2.IsLeader.ShouldBeFalse();

        LeaderInfo? schedulerLeader = await scheduler2.GetCurrentLeaderAsync();
        schedulerLeader.ShouldNotBeNull();
        schedulerLeader.LeaderId.ShouldBe("participant-1-scheduler");
    }

    [Fact]
    public async Task TryAcquireLeadership_WhenAlreadyLeader_ShouldRenew()
    {
        // Arrange
        if (!await IsRedisAvailableAsync())
            Assert.Fail("Redis is not available");

        var options = new RedisLeaderElectionOptions
        {
            ConnectionString = "localhost:6379",
            KeyPrefix = keyPrefix,
            Database = 0,
            LeaseDuration = TimeSpan.FromSeconds(45)
        };

        using var provider = new RedisLeaderElectionProvider(Options.Create(options), logger);
        await using ConnectionMultiplexer redis = await ConnectionMultiplexer.ConnectAsync("localhost:6379");
        IDatabase database = redis.GetDatabase();
        string key = $"{keyPrefix}:renew-group";

        (await provider.TryAcquireLeadershipAsync(
            "renew-group", "participant-1", new Dictionary<string, string> { { "version", "1" } }, TimeSpan.FromSeconds(10))).ShouldBeTrue();
        LeaderInfo first = (await provider.GetCurrentLeaderAsync("renew-group")).ShouldNotBeNull();

        // Shorten the expiry, so that the test can see that the renewal resets it.
        await database.KeyExpireAsync(key, TimeSpan.FromSeconds(5));
        await Task.Delay(TimeSpan.FromMilliseconds(50));

        // Act
        bool renewed = await provider.TryAcquireLeadershipAsync(
            "renew-group", "participant-1", new Dictionary<string, string> { { "version", "2" } }, TimeSpan.FromSeconds(10));

        // Assert
        renewed.ShouldBeTrue();

        LeaderInfo second = (await provider.GetCurrentLeaderAsync("renew-group")).ShouldNotBeNull();
        second.LeaderId.ShouldBe("participant-1");
        second.LeadershipAcquiredAt.ShouldBeGreaterThan(first.LeadershipAcquiredAt);
        second.LastHeartbeat.ShouldBeGreaterThan(first.LastHeartbeat);
        second.Metadata["version"].ShouldBe("2");

        TimeSpan? ttl = await database.KeyTimeToLiveAsync(key);
        ttl.ShouldNotBeNull();
        ttl.Value.ShouldBeGreaterThan(TimeSpan.FromSeconds(40));

        // The leader can still send heartbeats after the renewal.
        (await provider.UpdateHeartbeatAsync("renew-group", "participant-1", second.Metadata)).ShouldBeTrue();

        // Cleanup
        await provider.ReleaseLeadershipAsync("renew-group", "participant-1");
    }

    [Fact]
    public async Task TryAcquireLeadership_WhenAnotherParticipantLeads_ShouldNotChangeTheKey()
    {
        // Arrange
        if (!await IsRedisAvailableAsync())
            Assert.Fail("Redis is not available");

        var options = new RedisLeaderElectionOptions
        {
            ConnectionString = "localhost:6379",
            KeyPrefix = keyPrefix,
            Database = 0,
            LeaseDuration = TimeSpan.FromSeconds(45)
        };

        using var provider1 = new RedisLeaderElectionProvider(Options.Create(options), logger);
        using var provider2 = new RedisLeaderElectionProvider(Options.Create(options), logger);
        await using ConnectionMultiplexer redis = await ConnectionMultiplexer.ConnectAsync("localhost:6379");
        IDatabase database = redis.GetDatabase();
        string key = $"{keyPrefix}:contested-group";

        (await provider1.TryAcquireLeadershipAsync(
            "contested-group", "participant-1", new Dictionary<string, string> { { "owner", "1" } }, TimeSpan.FromSeconds(10))).ShouldBeTrue();
        (await provider1.TryAcquireLeadershipAsync(
            "contested-group", "participant-1", new Dictionary<string, string> { { "owner", "1" } }, TimeSpan.FromSeconds(10))).ShouldBeTrue();
        await database.KeyExpireAsync(key, TimeSpan.FromSeconds(30));
        RedisValue before = await database.StringGetAsync(key);

        // Act
        bool acquired = await provider2.TryAcquireLeadershipAsync(
            "contested-group", "participant-2", new Dictionary<string, string> { { "owner", "2" } }, TimeSpan.FromSeconds(10));

        // Assert
        acquired.ShouldBeFalse();
        (await database.StringGetAsync(key)).ShouldBe(before);
        TimeSpan? ttl = await database.KeyTimeToLiveAsync(key);
        ttl.ShouldNotBeNull();
        ttl.Value.ShouldBeLessThanOrEqualTo(TimeSpan.FromSeconds(30));
        (await provider2.IsLeaderAsync("contested-group", "participant-1")).ShouldBeTrue();

        // Cleanup
        await provider1.ReleaseLeadershipAsync("contested-group", "participant-1");
    }

    [Fact]
    public async Task TryAcquireLeadership_WhenKeyHoldsOtherData_ShouldReturnFalseAndKeepTheValue()
    {
        // Arrange
        if (!await IsRedisAvailableAsync())
            Assert.Fail("Redis is not available");

        var options = new RedisLeaderElectionOptions
        {
            ConnectionString = "localhost:6379",
            KeyPrefix = keyPrefix,
            Database = 0
        };

        using var provider = new RedisLeaderElectionProvider(Options.Create(options), logger);
        await using ConnectionMultiplexer redis = await ConnectionMultiplexer.ConnectAsync("localhost:6379");
        IDatabase database = redis.GetDatabase();
        string key = $"{keyPrefix}:foreign-group";

        try
        {
            foreach (string value in new[] { "not json", "42", "{\"LeaderId\":\"someone-else\"}" })
            {
                await database.StringSetAsync(key, value, TimeSpan.FromSeconds(30));

                // Act
                bool acquired = await provider.TryAcquireLeadershipAsync(
                    "foreign-group", "participant-1", new Dictionary<string, string>(), TimeSpan.FromSeconds(10));

                // Assert
                acquired.ShouldBeFalse();
                ((string?)await database.StringGetAsync(key)).ShouldBe(value);
            }
        }
        finally
        {
            await database.KeyDeleteAsync(key);
        }
    }

    [Fact]
    public async Task TryAcquireLeadership_AfterScriptCacheIsFlushed_ShouldStillWork()
    {
        // Arrange
        if (!await IsRedisAvailableAsync())
            Assert.Fail("Redis is not available");

        var options = new RedisLeaderElectionOptions
        {
            ConnectionString = "localhost:6379",
            KeyPrefix = keyPrefix,
            Database = 0
        };

        using var provider = new RedisLeaderElectionProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string>();
        (await provider.TryAcquireLeadershipAsync("flush-group", "participant-1", metadata, TimeSpan.FromSeconds(10))).ShouldBeTrue();

        // Act: remove the cached scripts, as a restart of Redis does.
        await using (ConnectionMultiplexer admin = await ConnectionMultiplexer.ConnectAsync("localhost:6379,allowAdmin=true"))
        {
            await admin.GetServer(admin.GetEndPoints()[0]).ScriptFlushAsync();
        }

        // Assert
        (await provider.TryAcquireLeadershipAsync("flush-group", "participant-1", metadata, TimeSpan.FromSeconds(10))).ShouldBeTrue();
        (await provider.IsLeaderAsync("flush-group", "participant-1")).ShouldBeTrue();

        // Cleanup
        await provider.ReleaseLeadershipAsync("flush-group", "participant-1");
    }

    [Fact]
    public async Task ServiceTryAcquireLeadership_WhenAlreadyLeader_ShouldStayLeader()
    {
        // Arrange
        if (!await IsRedisAvailableAsync())
            Assert.Fail("Redis is not available");

        host1 = Host.CreateDefaultBuilder()
            .ConfigureServices(services =>
            {
                services.AddLogging(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Warning));
                services.AddRedisLeaderElection(
                    options =>
                    {
                        options.ConnectionString = "localhost:6379";
                        options.KeyPrefix = keyPrefix;
                    },
                    options =>
                    {
                        options.ElectionGroup = "service-renew-group";
                        options.ParticipantId = "participant-1";
                        options.AutoStart = false;
                    });
            })
            .Build();
        await host1.StartAsync();

        ILeaderElectionService service = host1.Services.GetRequiredService<ILeaderElectionService>();
        (await service.TryAcquireLeadershipAsync()).ShouldBeTrue();
        service.IsLeader.ShouldBeTrue();

        // Act
        bool acquiredAgain = await service.TryAcquireLeadershipAsync();

        // Assert
        acquiredAgain.ShouldBeTrue();
        service.IsLeader.ShouldBeTrue();
        LeaderInfo? leader = await service.GetCurrentLeaderAsync();
        leader.ShouldNotBeNull();
        leader.LeaderId.ShouldBe("participant-1");

        // Cleanup
        await service.ReleaseLeadershipAsync();
    }

    private IHost CreateKeyedHost(string participantId)
    {
        return Host.CreateDefaultBuilder()
            .ConfigureServices(services =>
            {
                services.AddLogging(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Warning));
                foreach (string name in new[] { "scheduler", "cleanup" })
                {
                    services.AddKeyedRedisLeaderElection(
                        name,
                        options =>
                        {
                            options.ConnectionString = "localhost:6379";
                            options.KeyPrefix = keyPrefix;
                        },
                        options =>
                        {
                            options.ParticipantId = $"{participantId}-{name}";
                            options.HeartbeatInterval = TimeSpan.FromMilliseconds(200);
                            options.LockTimeout = TimeSpan.FromSeconds(1);
                            options.ElectionInterval = TimeSpan.FromMilliseconds(200);
                        });
                }
            })
            .Build();
    }

    private static IHost CreateHost(string participantId)
    {
        return Host.CreateDefaultBuilder()
            .ConfigureServices(services =>
            {
                services.AddLogging(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Warning));
                services.AddRedisLeaderElection("localhost:6379", options =>
                {
                    options.ElectionGroup = "integration-test";
                    options.ParticipantId = participantId;
                    options.HeartbeatInterval = TimeSpan.FromSeconds(5);
                });
            })
            .Build();
    }

    private async Task<bool> IsRedisAvailableAsync()
    {
        try
        {
            var options = new RedisLeaderElectionOptions
            {
                ConnectionString = "localhost:6379",
                KeyPrefix = "health-check",
                Database = 0
            };

            using var provider = new RedisLeaderElectionProvider(
                Options.Create(options),
                logger);

            return await provider.HealthCheckAsync();
        }
        catch
        {
            return false;
        }
    }
}

