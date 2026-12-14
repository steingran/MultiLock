using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiLock.Consul;
using MultiLock.Tests;
using Shouldly;
using Xunit;

namespace MultiLock.IntegrationTests;

[Collection("Consul")]
public class ConsulIntegrationTests : IAsyncLifetime
{
    private readonly ILogger<ConsulLeaderElectionProvider> logger;
    private readonly string keyPrefix;
    private IHost? host1;
    private IHost? host2;

    public ConsulIntegrationTests()
    {
        ILoggerFactory loggerFactory = LoggerFactory.Create(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Warning));
        logger = loggerFactory.CreateLogger<ConsulLeaderElectionProvider>();
        keyPrefix = $"test-leader-election-{Guid.NewGuid():N}";
    }

    public async Task InitializeAsync()
    {
        // Wait for Consul to be ready
        await TestHelpers.WaitForConditionAsync(
            IsConsulAvailableAsync,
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

        // Remove the keys that this test wrote. A released key keeps its value, because the sessions release
        // the lock rather than delete the key.
        try
        {
            using var consulClient = new global::Consul.ConsulClient(config => config.Address = new Uri("http://localhost:8500"));
            await consulClient.KV.DeleteTree(keyPrefix);
        }
        catch (Exception)
        {
            // Consul is not available; there is nothing to clean up.
        }
    }

    [Fact]
    public async Task HealthCheck_WithConsul_ShouldReturnTrue()
    {
        // Arrange
        if (!await IsConsulAvailableAsync())
            Assert.Fail("Consul is not available");

        var options = new ConsulLeaderElectionOptions
        {
            Address = "http://localhost:8500",
            KeyPrefix = keyPrefix,
            SessionTtl = TimeSpan.FromSeconds(60),
            SessionLockDelay = TimeSpan.FromSeconds(15)
        };

        using var provider = new ConsulLeaderElectionProvider(
            Options.Create(options),
            logger);

        // Act
        bool isHealthy = await provider.HealthCheckAsync();

        // Assert
        isHealthy.ShouldBeTrue();
    }

    [Fact]
    public async Task TryAcquireLeadership_WithConsul_ShouldSucceed()
    {
        // Arrange
        if (!await IsConsulAvailableAsync())
            Assert.Fail("Consul is not available");

        var options = new ConsulLeaderElectionOptions
        {
            Address = "http://localhost:8500",
            KeyPrefix = keyPrefix,
            SessionTtl = TimeSpan.FromSeconds(60),
            SessionLockDelay = TimeSpan.FromSeconds(15)
        };

        using var provider = new ConsulLeaderElectionProvider(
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
    public async Task HeartbeatAndRelease_WithACanceledToken_ThrowOperationCanceledException()
    {
        // Arrange: hold leadership. The canceled token stops each call while it waits for the group's gate,
        // before it reaches Consul; ConsulProviderTests covers a cancellation while a call to Consul is in flight.
        if (!await IsConsulAvailableAsync())
            Assert.Fail("Consul is not available");

        var options = new ConsulLeaderElectionOptions
        {
            Address = "http://localhost:8500",
            KeyPrefix = keyPrefix,
            SessionTtl = TimeSpan.FromSeconds(60),
            SessionLockDelay = TimeSpan.FromSeconds(15)
        };

        using var provider = new ConsulLeaderElectionProvider(
            Options.Create(options),
            logger);

        var metadata = new Dictionary<string, string>();
        bool acquired = await provider.TryAcquireLeadershipAsync(
            "canceled-group",
            "participant-1",
            metadata,
            TimeSpan.FromMinutes(5));
        acquired.ShouldBeTrue();

        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();

        // Act & Assert: the cancellation must not be wrapped in LeaderElectionProviderException (issue #229).
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.TryAcquireLeadershipAsync("canceled-group", "participant-1", metadata, TimeSpan.FromMinutes(5), canceled.Token));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.UpdateHeartbeatAsync("canceled-group", "participant-1", metadata, canceled.Token));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.ReleaseLeadershipAsync("canceled-group", "participant-1", canceled.Token));
    }

    [Fact]
    public async Task TryAcquireLeadership_WhenAlreadyAcquired_ShouldReturnFalse()
    {
        // Arrange
        if (!await IsConsulAvailableAsync())
            Assert.Fail("Consul is not available");

        var options = new ConsulLeaderElectionOptions
        {
            Address = "http://localhost:8500",
            KeyPrefix = keyPrefix,
            SessionTtl = TimeSpan.FromSeconds(60),
            SessionLockDelay = TimeSpan.FromSeconds(15)
        };

        using var provider1 = new ConsulLeaderElectionProvider(
            Options.Create(options),
            logger);

        using var provider2 = new ConsulLeaderElectionProvider(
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
        if (!await IsConsulAvailableAsync())
            Assert.Fail("Consul is not available");

        var options = new ConsulLeaderElectionOptions
        {
            Address = "http://localhost:8500",
            KeyPrefix = keyPrefix,
            SessionTtl = TimeSpan.FromSeconds(60),
            SessionLockDelay = TimeSpan.FromSeconds(15)
        };

        using var provider1 = new ConsulLeaderElectionProvider(
            Options.Create(options),
            logger);

        using var provider2 = new ConsulLeaderElectionProvider(
            Options.Create(options),
            logger);

        var metadata = new Dictionary<string, string> { { "key", "value" } };

        // Act
        bool acquired1 = await provider1.TryAcquireLeadershipAsync(
            "test-group",
            "participant-1",
            metadata,
            TimeSpan.FromMinutes(5));

        acquired1.ShouldBeTrue();

        await provider1.ReleaseLeadershipAsync("test-group", "participant-1");

        // Wait for Consul's SessionLockDelay to expire by polling for leadership acquisition
        bool acquired2 = false;
        await TestHelpers.WaitForConditionAsync(
            async () =>
            {
                acquired2 = await provider2.TryAcquireLeadershipAsync(
                    "test-group",
                    "participant-2",
                    metadata,
                    TimeSpan.FromMinutes(5));
                return acquired2;
            },
            TimeSpan.FromSeconds(20),
            CancellationToken.None);

        // Assert
        acquired2.ShouldBeTrue();

        // Cleanup
        await provider2.ReleaseLeadershipAsync("test-group", "participant-2");
    }

    [Fact]
    public async Task UpdateHeartbeat_AsLeader_ShouldSucceed()
    {
        // Arrange
        if (!await IsConsulAvailableAsync())
            Assert.Fail("Consul is not available");

        var options = new ConsulLeaderElectionOptions
        {
            Address = "http://localhost:8500",
            KeyPrefix = keyPrefix,
            SessionTtl = TimeSpan.FromSeconds(60),
            SessionLockDelay = TimeSpan.FromSeconds(15)
        };

        using var provider = new ConsulLeaderElectionProvider(
            Options.Create(options),
            logger);

        var metadata = new Dictionary<string, string> { { "key", "value" } };

        // Act
        await provider.TryAcquireLeadershipAsync(
            "test-group",
            "participant-1",
            metadata,
            TimeSpan.FromMinutes(5));

        bool heartbeatUpdated = await provider.UpdateHeartbeatAsync("test-group", "participant-1", metadata);

        // Assert
        heartbeatUpdated.ShouldBeTrue();

        // Cleanup
        await provider.ReleaseLeadershipAsync("test-group", "participant-1");
    }

    [Fact]
    public async Task UpdateHeartbeat_AsNonLeader_ShouldReturnFalse()
    {
        // Arrange
        if (!await IsConsulAvailableAsync())
            Assert.Fail("Consul is not available");

        var options = new ConsulLeaderElectionOptions
        {
            Address = "http://localhost:8500",
            KeyPrefix = keyPrefix,
            SessionTtl = TimeSpan.FromSeconds(60),
            SessionLockDelay = TimeSpan.FromSeconds(15)
        };

        using var provider = new ConsulLeaderElectionProvider(
            Options.Create(options),
            logger);

        // Act
        var metadata = new Dictionary<string, string> { { "test", "value" } };
        bool heartbeatUpdated = await provider.UpdateHeartbeatAsync("test-group", "participant-1", metadata);

        // Assert
        heartbeatUpdated.ShouldBeFalse();
    }

    [Fact]
    public async Task IsLeader_WhenLeader_ShouldReturnTrue()
    {
        // Arrange
        if (!await IsConsulAvailableAsync())
            Assert.Fail("Consul is not available");

        var options = new ConsulLeaderElectionOptions
        {
            Address = "http://localhost:8500",
            KeyPrefix = keyPrefix,
            SessionTtl = TimeSpan.FromSeconds(60),
            SessionLockDelay = TimeSpan.FromSeconds(15)
        };

        using var provider = new ConsulLeaderElectionProvider(
            Options.Create(options),
            logger);

        var metadata = new Dictionary<string, string> { { "key", "value" } };

        // Act
        await provider.TryAcquireLeadershipAsync(
            "test-group",
            "participant-1",
            metadata,
            TimeSpan.FromMinutes(5));

        bool isLeader = await provider.IsLeaderAsync("test-group", "participant-1");

        // Assert
        isLeader.ShouldBeTrue();

        // Cleanup
        await provider.ReleaseLeadershipAsync("test-group", "participant-1");
    }

    [Fact]
    public async Task GetCurrentLeader_AfterRelease_ShouldReturnNull()
    {
        // Arrange
        if (!await IsConsulAvailableAsync())
            Assert.Fail("Consul is not available");

        var options = new ConsulLeaderElectionOptions
        {
            Address = "http://localhost:8500",
            KeyPrefix = keyPrefix,
            SessionTtl = TimeSpan.FromSeconds(60),
            SessionLockDelay = TimeSpan.FromSeconds(15)
        };

        using var leader = new ConsulLeaderElectionProvider(Options.Create(options), logger);
        using var observer = new ConsulLeaderElectionProvider(Options.Create(options), logger);

        var metadata = new Dictionary<string, string> { { "key", "value" } };
        bool acquired = await leader.TryAcquireLeadershipAsync("released-group", "participant-1", metadata, TimeSpan.FromMinutes(5));
        acquired.ShouldBeTrue();

        // Act: releasing destroys the session, which unlocks the key but keeps its value (issue #225).
        await leader.ReleaseLeadershipAsync("released-group", "participant-1");

        // Assert
        (await leader.GetCurrentLeaderAsync("released-group")).ShouldBeNull();
        (await leader.IsLeaderAsync("released-group", "participant-1")).ShouldBeFalse();
        (await observer.GetCurrentLeaderAsync("released-group")).ShouldBeNull();
        (await observer.IsLeaderAsync("released-group", "participant-1")).ShouldBeFalse();
    }

    [Fact]
    public async Task GetCurrentLeader_AfterTheSessionIsInvalidated_ShouldReturnNull()
    {
        // Arrange
        if (!await IsConsulAvailableAsync())
            Assert.Fail("Consul is not available");

        var options = new ConsulLeaderElectionOptions
        {
            Address = "http://localhost:8500",
            KeyPrefix = keyPrefix,
            SessionTtl = TimeSpan.FromSeconds(60),
            SessionLockDelay = TimeSpan.FromSeconds(15)
        };

        using var leader = new ConsulLeaderElectionProvider(Options.Create(options), logger);
        using var observer = new ConsulLeaderElectionProvider(Options.Create(options), logger);
        using var consulClient = new global::Consul.ConsulClient(config => config.Address = new Uri("http://localhost:8500"));

        var metadata = new Dictionary<string, string> { { "key", "value" } };
        bool acquired = await leader.TryAcquireLeadershipAsync("invalidated-group", "participant-1", metadata, TimeSpan.FromMinutes(5));
        acquired.ShouldBeTrue();
        (await observer.IsLeaderAsync("invalidated-group", "participant-1")).ShouldBeTrue();

        // Act: invalidate the leader's session behind its back, as Consul does when the session TTL expires.
        // The default session behavior (release) unlocks the key but keeps its value.
        global::Consul.QueryResult<global::Consul.KVPair> pair = await consulClient.KV.Get($"{keyPrefix}/invalidated-group");
        string sessionId = pair.Response.Session.ShouldNotBeNull();
        await consulClient.Session.Destroy(sessionId);

        global::Consul.QueryResult<global::Consul.KVPair> unlocked = await consulClient.KV.Get($"{keyPrefix}/invalidated-group");
        unlocked.Response.ShouldNotBeNull("the key must stay, so that the read has to check the lock");
        unlocked.Response.Value.ShouldBe(pair.Response.Value, "the value must stay, so that the read has to check the lock");
        unlocked.Response.Session.ShouldBeNullOrEmpty();

        // Assert
        (await observer.GetCurrentLeaderAsync("invalidated-group")).ShouldBeNull();
        (await observer.IsLeaderAsync("invalidated-group", "participant-1")).ShouldBeFalse();
        (await leader.IsLeaderAsync("invalidated-group", "participant-1")).ShouldBeFalse();
        (await leader.UpdateHeartbeatAsync("invalidated-group", "participant-1", metadata)).ShouldBeFalse();
    }

    [Fact]
    public async Task UpdateHeartbeat_WhenTheKeyIsNoLongerLockedByTheSession_ShouldReturnFalse()
    {
        // Arrange
        if (!await IsConsulAvailableAsync())
            Assert.Fail("Consul is not available");

        var options = new ConsulLeaderElectionOptions
        {
            Address = "http://localhost:8500",
            KeyPrefix = keyPrefix,
            SessionTtl = TimeSpan.FromSeconds(60),
            SessionLockDelay = TimeSpan.FromSeconds(15)
        };

        using var leader = new ConsulLeaderElectionProvider(Options.Create(options), logger);
        using var consulClient = new global::Consul.ConsulClient(config => config.Address = new Uri("http://localhost:8500"));

        var metadata = new Dictionary<string, string> { { "key", "value" } };
        bool acquired = await leader.TryAcquireLeadershipAsync("deleted-key-group", "participant-1", metadata, TimeSpan.FromMinutes(5));
        acquired.ShouldBeTrue();

        // Act: delete the key while the leader's session stays alive, so the session renews but no longer locks the key.
        await consulClient.KV.Delete($"{keyPrefix}/deleted-key-group");

        // Assert
        (await leader.UpdateHeartbeatAsync("deleted-key-group", "participant-1", metadata)).ShouldBeFalse();
        (await leader.GetCurrentLeaderAsync("deleted-key-group")).ShouldBeNull();

        // Cleanup: the provider forgot the session, so release finds nothing to destroy; the session expires on its own.
        await leader.ReleaseLeadershipAsync("deleted-key-group", "participant-1");
    }

    [Fact]
    public async Task TryAcquireLeadership_WhileLeading_ShouldRenewWithTheSameSession()
    {
        // Arrange
        if (!await IsConsulAvailableAsync())
            Assert.Fail("Consul is not available");

        ConsulLeaderElectionOptions options = RenewalOptions();
        using var leader = new ConsulLeaderElectionProvider(Options.Create(options), logger);
        using var challenger = new ConsulLeaderElectionProvider(Options.Create(options), logger);
        using var consulClient = new global::Consul.ConsulClient(config => config.Address = new Uri("http://localhost:8500"));
        string key = $"{keyPrefix}/renew-group";

        (await leader.TryAcquireLeadershipAsync("renew-group", "participant-1",
            new Dictionary<string, string> { { "key", "first" } }, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        string sessionId = (await consulClient.KV.Get(key)).Response.Session.ShouldNotBeNull();
        LeaderInfo first = (await leader.GetCurrentLeaderAsync("renew-group")).ShouldNotBeNull();
        await Task.Delay(TimeSpan.FromMilliseconds(50));

        // Act: acquiring again while leading is a renewal (issue #226).
        bool renewed = await leader.TryAcquireLeadershipAsync("renew-group", "participant-1",
            new Dictionary<string, string> { { "key", "second" } }, TimeSpan.FromMinutes(5));

        // Assert
        renewed.ShouldBeTrue();
        (await consulClient.KV.Get(key)).Response.Session.ShouldBe(sessionId, "a renewal keeps the session that locks the key");
        LeaderInfo second = (await challenger.GetCurrentLeaderAsync("renew-group")).ShouldNotBeNull();
        second.LeaderId.ShouldBe("participant-1");
        second.LeadershipAcquiredAt.ShouldBeGreaterThan(first.LeadershipAcquiredAt);
        second.LastHeartbeat.ShouldBeGreaterThan(first.LastHeartbeat);
        second.Metadata["key"].ShouldBe("second");
        (await challenger.TryAcquireLeadershipAsync("renew-group", "participant-2",
            new Dictionary<string, string>(), TimeSpan.FromMinutes(5))).ShouldBeFalse();
        (await leader.UpdateHeartbeatAsync("renew-group", "participant-1", new Dictionary<string, string>())).ShouldBeTrue();

        // Cleanup
        await leader.ReleaseLeadershipAsync("renew-group", "participant-1");
        (await challenger.GetCurrentLeaderAsync("renew-group")).ShouldBeNull();
    }

    [Fact]
    public async Task TryAcquireLeadership_ForAnotherParticipantOfTheSameProvider_ShouldReturnFalse()
    {
        // Arrange
        if (!await IsConsulAvailableAsync())
            Assert.Fail("Consul is not available");

        using var provider = new ConsulLeaderElectionProvider(Options.Create(RenewalOptions()), logger);
        using var consulClient = new global::Consul.ConsulClient(config => config.Address = new Uri("http://localhost:8500"));
        string key = $"{keyPrefix}/shared-provider-group";

        (await provider.TryAcquireLeadershipAsync("shared-provider-group", "participant-1",
            new Dictionary<string, string> { { "key", "value" } }, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        global::Consul.KVPair before = (await consulClient.KV.Get(key)).Response;

        // Act
        bool acquired = await provider.TryAcquireLeadershipAsync("shared-provider-group", "participant-2",
            new Dictionary<string, string>(), TimeSpan.FromMinutes(5));

        // Assert: the session of this provider locks the key for participant-1, so participant-2 does not lead.
        acquired.ShouldBeFalse();
        global::Consul.KVPair after = (await consulClient.KV.Get(key)).Response;
        after.Session.ShouldBe(before.Session);
        after.ModifyIndex.ShouldBe(before.ModifyIndex, "the value of the leader must stay untouched");
        (await provider.IsLeaderAsync("shared-provider-group", "participant-1")).ShouldBeTrue();
        (await provider.UpdateHeartbeatAsync("shared-provider-group", "participant-1", new Dictionary<string, string>())).ShouldBeTrue();

        // Cleanup
        await provider.ReleaseLeadershipAsync("shared-provider-group", "participant-1");
    }

    [Fact]
    public async Task TryAcquireLeadership_ByAnotherParticipantOfTheSameProvider_ShouldNotKeepTheLeaderAlive()
    {
        // Arrange: the leader stops heartbeating; only the other participant keeps trying to acquire.
        if (!await IsConsulAvailableAsync())
            Assert.Fail("Consul is not available");

        ConsulLeaderElectionOptions options = RenewalOptions();
        options.SessionTtl = TimeSpan.FromSeconds(10);
        using var provider = new ConsulLeaderElectionProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string>();

        (await provider.TryAcquireLeadershipAsync("abandoned-group", "participant-1", metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();

        // Act: Consul may keep a session for up to twice its TTL, so the other participant gets the key within
        // about 20 seconds, unless its attempts renew the leader's session.
        bool acquired = false;
        DateTime deadline = DateTime.UtcNow.AddSeconds(45);
        while (!acquired && DateTime.UtcNow < deadline)
        {
            acquired = await provider.TryAcquireLeadershipAsync("abandoned-group", "participant-2", metadata, TimeSpan.FromMinutes(5));
            if (!acquired)
                await Task.Delay(TimeSpan.FromSeconds(1));
        }

        // Assert
        acquired.ShouldBeTrue("attempts by another participant must not renew the session of the leader");
        (await provider.IsLeaderAsync("abandoned-group", "participant-2")).ShouldBeTrue();
        (await provider.UpdateHeartbeatAsync("abandoned-group", "participant-1", metadata)).ShouldBeFalse();
        (await provider.UpdateHeartbeatAsync("abandoned-group", "participant-2", metadata)).ShouldBeTrue();

        // A release by the former leader must not end the leadership of participant-2.
        await provider.ReleaseLeadershipAsync("abandoned-group", "participant-1");
        (await provider.IsLeaderAsync("abandoned-group", "participant-2")).ShouldBeTrue();
        (await provider.UpdateHeartbeatAsync("abandoned-group", "participant-2", metadata)).ShouldBeTrue();

        // Cleanup
        await provider.ReleaseLeadershipAsync("abandoned-group", "participant-2");
    }

    [Fact]
    public async Task TryAcquireLeadership_AfterTheSessionIsInvalidated_ShouldAcquireWithANewSession()
    {
        // Arrange
        if (!await IsConsulAvailableAsync())
            Assert.Fail("Consul is not available");

        using var leader = new ConsulLeaderElectionProvider(Options.Create(RenewalOptions()), logger);
        using var consulClient = new global::Consul.ConsulClient(config => config.Address = new Uri("http://localhost:8500"));
        string key = $"{keyPrefix}/reacquire-invalidated-group";
        var metadata = new Dictionary<string, string>();

        (await leader.TryAcquireLeadershipAsync("reacquire-invalidated-group", "participant-1", metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        string oldSession = (await consulClient.KV.Get(key)).Response.Session.ShouldNotBeNull();

        // Invalidate the session behind the provider's back, as Consul does when the session TTL expires.
        await consulClient.Session.Destroy(oldSession);

        // Act
        bool acquired = await leader.TryAcquireLeadershipAsync("reacquire-invalidated-group", "participant-1", metadata, TimeSpan.FromMinutes(5));

        // Assert
        acquired.ShouldBeTrue();
        string newSession = (await consulClient.KV.Get(key)).Response.Session.ShouldNotBeNull();
        newSession.ShouldNotBe(oldSession);
        (await leader.IsLeaderAsync("reacquire-invalidated-group", "participant-1")).ShouldBeTrue();
        (await leader.UpdateHeartbeatAsync("reacquire-invalidated-group", "participant-1", metadata)).ShouldBeTrue();

        // Cleanup: the release destroys the new session, so the provider registered it.
        await leader.ReleaseLeadershipAsync("reacquire-invalidated-group", "participant-1");
        (await consulClient.Session.Info(newSession)).Response.ShouldBeNull();
    }

    [Fact]
    public async Task TryAcquireLeadership_AfterTheKeyIsDeleted_ShouldAcquireWithANewSessionAndDestroyTheOldOne()
    {
        // Arrange
        if (!await IsConsulAvailableAsync())
            Assert.Fail("Consul is not available");

        using var leader = new ConsulLeaderElectionProvider(Options.Create(RenewalOptions()), logger);
        using var consulClient = new global::Consul.ConsulClient(config => config.Address = new Uri("http://localhost:8500"));
        string key = $"{keyPrefix}/reacquire-deleted-group";
        var metadata = new Dictionary<string, string>();

        (await leader.TryAcquireLeadershipAsync("reacquire-deleted-group", "participant-1", metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        string oldSession = (await consulClient.KV.Get(key)).Response.Session.ShouldNotBeNull();

        // Delete the key while the session stays alive, so the session renews but no longer locks the key.
        await consulClient.KV.Delete(key);

        // Act
        bool acquired = await leader.TryAcquireLeadershipAsync("reacquire-deleted-group", "participant-1", metadata, TimeSpan.FromMinutes(5));

        // Assert
        acquired.ShouldBeTrue();
        string newSession = (await consulClient.KV.Get(key)).Response.Session.ShouldNotBeNull();
        newSession.ShouldNotBe(oldSession);
        (await consulClient.Session.Info(oldSession)).Response.ShouldBeNull("the session that lost the key must not linger until its TTL");

        // Cleanup
        await leader.ReleaseLeadershipAsync("reacquire-deleted-group", "participant-1");
    }

    [Fact]
    public async Task TryAcquireLeadership_ConcurrentCallsWhileLeading_ShouldAllReturnTrueAndKeepOneSession()
    {
        // Arrange
        if (!await IsConsulAvailableAsync())
            Assert.Fail("Consul is not available");

        using var leader = new ConsulLeaderElectionProvider(Options.Create(RenewalOptions()), logger);
        using var consulClient = new global::Consul.ConsulClient(config => config.Address = new Uri("http://localhost:8500"));
        string participantId = $"participant-{Guid.NewGuid():N}";
        var metadata = new Dictionary<string, string>();

        // Act: concurrent first acquisitions and renewals of the same group on the same provider.
        bool[] results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            leader.TryAcquireLeadershipAsync("concurrent-group", participantId, metadata, TimeSpan.FromMinutes(5))));

        // Assert
        results.ShouldAllBe(result => result);
        global::Consul.QueryResult<global::Consul.SessionEntry[]> sessions = await consulClient.Session.List();
        sessions.Response.Count(session => session.Name == $"leader-election-{participantId}").ShouldBe(1);

        // Cleanup
        await leader.ReleaseLeadershipAsync("concurrent-group", participantId);
    }

    [Fact]
    public async Task Consul_LeaderElection_ShouldWork()
    {
        // Arrange
        if (!await IsConsulAvailableAsync())
            Assert.Fail("Consul is not available");

        host1 = CreateHost("participant-1");
        host2 = CreateHost("participant-2");

        await host1.StartAsync();
        await host2.StartAsync();

        ILeaderElectionService leaderElection1 = host1.Services.GetRequiredService<ILeaderElectionService>();
        ILeaderElectionService leaderElection2 = host2.Services.GetRequiredService<ILeaderElectionService>();

        // Start the services - this will trigger the initial election process
        await leaderElection1.StartAsync();
        await leaderElection2.StartAsync();

        // Wait for the initial election process to complete by checking if leadership state is determined
        await TestHelpers.WaitForConditionAsync(
            () => leaderElection1.IsLeader || leaderElection2.IsLeader,
            TimeSpan.FromSeconds(5),
            CancellationToken.None);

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

        // Wait for Consul's SessionLockDelay to expire by polling for leadership acquisition
        bool becameLeader = false;
        await TestHelpers.WaitForConditionAsync(
            async () =>
            {
                becameLeader = await follower.TryAcquireLeadershipAsync();
                return becameLeader;
            },
            TimeSpan.FromSeconds(20),
            CancellationToken.None);

        becameLeader.ShouldBeTrue();
        follower.IsLeader.ShouldBeTrue();
    }

    [Fact]
    public async Task Consul_ReleaseLeadership_ShouldAllowNewLeader_WithEventDriven()
    {
        // Arrange
        if (!await IsConsulAvailableAsync())
            Assert.Fail("Consul is not available");

        var options = new ConsulLeaderElectionOptions
        {
            Address = "http://localhost:8500",
            KeyPrefix = keyPrefix,
            SessionTtl = TimeSpan.FromSeconds(60),
            SessionLockDelay = TimeSpan.FromSeconds(15)
        };

        using var provider1 = new ConsulLeaderElectionProvider(
            Options.Create(options),
            logger);

        using var provider2 = new ConsulLeaderElectionProvider(
            Options.Create(options),
            logger);

        var metadata = new Dictionary<string, string> { { "key", "value" } };

        // Act - First provider acquires leadership
        bool acquired1 = await provider1.TryAcquireLeadershipAsync(
            "test-group",
            "participant-1",
            metadata,
            TimeSpan.FromMinutes(5));

        acquired1.ShouldBeTrue();

        // Release leadership
        await provider1.ReleaseLeadershipAsync("test-group", "participant-1");

        // Wait for new leader using event-driven approach
        bool acquired2 = false;
        await TestHelpers.WaitForConditionAsync(
            async () =>
            {
                acquired2 = await provider2.TryAcquireLeadershipAsync(
                    "test-group",
                    "participant-2",
                    metadata,
                    TimeSpan.FromMinutes(5));
                return acquired2;
            },
            TimeSpan.FromSeconds(20),
            CancellationToken.None);

        // Assert
        acquired2.ShouldBeTrue();

        // Cleanup
        await provider2.ReleaseLeadershipAsync("test-group", "participant-2");
    }

    [Fact]
    public async Task Consul_LeaderElection_ShouldWork_WithEventDrivenWaiting()
    {
        // Arrange
        if (!await IsConsulAvailableAsync())
            Assert.Fail("Consul is not available");

        // Use a unique election group to avoid conflicts with other tests
        string uniqueElectionGroup = $"event-driven-test-{Guid.NewGuid()}";
        host1 = CreateHost("leader-1", uniqueElectionGroup);
        host2 = CreateHost("follower-1", uniqueElectionGroup);

        await host1.StartAsync();
        await host2.StartAsync();

        var leader = host1.Services.GetRequiredService<ILeaderElectionService>();
        var follower = host2.Services.GetRequiredService<ILeaderElectionService>();

        // Start the services - this will trigger the initial election process
        await leader.StartAsync();
        await follower.StartAsync();

        // Act - Wait for leader to be elected using event-driven approach (synchronous condition)
        await TestHelpers.WaitForConditionAsync(
            () => leader.IsLeader || follower.IsLeader,
            TimeSpan.FromSeconds(20),
            CancellationToken.None);

        // Determine which one became leader
        ILeaderElectionService actualLeader = leader.IsLeader ? leader : follower;
        ILeaderElectionService actualFollower = leader.IsLeader ? follower : leader;

        actualLeader.IsLeader.ShouldBeTrue();
        actualFollower.IsLeader.ShouldBeFalse();

        // Release leadership and wait for follower to acquire it
        await actualLeader.ReleaseLeadershipAsync();

        // Wait for Consul's SessionLockDelay to expire by polling for leadership acquisition
        bool becameLeader = false;
        await TestHelpers.WaitForConditionAsync(
            async () =>
            {
                becameLeader = await actualFollower.TryAcquireLeadershipAsync();
                return becameLeader;
            },
            TimeSpan.FromSeconds(20),
            CancellationToken.None);

        // Assert
        becameLeader.ShouldBeTrue();
        actualFollower.IsLeader.ShouldBeTrue();
        actualLeader.IsLeader.ShouldBeFalse();
    }

    private static IHost CreateHost(string participantId, string? electionGroup = null)
    {
        return Host.CreateDefaultBuilder()
            .ConfigureServices(services =>
            {
                services.AddLogging(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Warning));
                services.AddConsulLeaderElection("http://localhost:8500", options =>
                {
                    options.ElectionGroup = electionGroup ?? "integration-test";
                    options.ParticipantId = participantId;
                    options.HeartbeatInterval = TimeSpan.FromSeconds(5);
                });
            })
            .Build();
    }

    /// <summary>
    /// Options without a lock delay, so that a session that replaces an invalidated one can lock the key at once.
    /// </summary>
    private ConsulLeaderElectionOptions RenewalOptions() => new()
    {
        Address = "http://localhost:8500",
        KeyPrefix = keyPrefix,
        SessionTtl = TimeSpan.FromSeconds(60),
        SessionLockDelay = TimeSpan.Zero
    };

    private async Task<bool> IsConsulAvailableAsync()
    {
        try
        {
            var options = new ConsulLeaderElectionOptions
            {
                Address = "http://localhost:8500",
                KeyPrefix = "health-check",
                SessionTtl = TimeSpan.FromSeconds(60),
                SessionLockDelay = TimeSpan.FromSeconds(15)
            };

            using var provider = new ConsulLeaderElectionProvider(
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

