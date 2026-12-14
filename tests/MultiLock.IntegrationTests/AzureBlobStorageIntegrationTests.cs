using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiLock.AzureBlobStorage;
using MultiLock.Tests;
using Shouldly;
using Xunit;

namespace MultiLock.IntegrationTests;

[Collection("AzureBlobStorage")]
[Trait("Category", "Integration")]
public class AzureBlobStorageIntegrationTests : IAsyncLifetime
{
    private const string connectionString = "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;BlobEndpoint=http://127.0.0.1:10000/devstoreaccount1;";
    private readonly ILogger<AzureBlobStorageLeaderElectionProvider> logger;
    private readonly string containerName;
    private IHost? host1;
    private IHost? host2;

    public AzureBlobStorageIntegrationTests()
    {
        ILoggerFactory loggerFactory = LoggerFactory.Create(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Warning));
        logger = loggerFactory.CreateLogger<AzureBlobStorageLeaderElectionProvider>();
        containerName = $"test-leader-election-{Guid.NewGuid():N}";
    }

    public async Task InitializeAsync()
    {
        // Wait for Azurite to be ready
        await TestHelpers.WaitForConditionAsync(
            IsAzuriteAvailableAsync,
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

        try
        {
            await new BlobServiceClient(connectionString).GetBlobContainerClient(containerName).DeleteIfExistsAsync();
        }
        catch (RequestFailedException)
        {
            // Azurite is not available; there is nothing to clean up.
        }
    }

    [Fact]
    public async Task HealthCheck_WithAzurite_ShouldReturnTrue()
    {
        // Arrange
        if (!await IsAzuriteAvailableAsync())
            Assert.Fail("Azurite is not available");

        var options = new AzureBlobStorageLeaderElectionOptions
        {
            ConnectionString = connectionString,
            ContainerName = containerName,
            AutoCreateContainer = true
        };

        using var provider = new AzureBlobStorageLeaderElectionProvider(
            Options.Create(options),
            logger);

        // Act
        bool isHealthy = await provider.HealthCheckAsync();

        // Assert
        isHealthy.ShouldBeTrue();
    }

    [Fact]
    public async Task TryAcquireLeadership_WithAzurite_ShouldSucceed()
    {
        // Arrange
        if (!await IsAzuriteAvailableAsync())
            Assert.Fail("Azurite is not available");

        var options = new AzureBlobStorageLeaderElectionOptions
        {
            ConnectionString = connectionString,
            ContainerName = containerName,
            AutoCreateContainer = true
        };

        using var provider = new AzureBlobStorageLeaderElectionProvider(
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
        if (!await IsAzuriteAvailableAsync())
            Assert.Fail("Azurite is not available");

        var options = new AzureBlobStorageLeaderElectionOptions
        {
            ConnectionString = connectionString,
            ContainerName = containerName,
            AutoCreateContainer = true
        };

        using var provider1 = new AzureBlobStorageLeaderElectionProvider(
            Options.Create(options),
            logger);

        using var provider2 = new AzureBlobStorageLeaderElectionProvider(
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
        if (!await IsAzuriteAvailableAsync())
            Assert.Fail("Azurite is not available");

        var options = new AzureBlobStorageLeaderElectionOptions
        {
            ConnectionString = connectionString,
            ContainerName = containerName,
            AutoCreateContainer = true
        };

        using var provider1 = new AzureBlobStorageLeaderElectionProvider(
            Options.Create(options),
            logger);

        using var provider2 = new AzureBlobStorageLeaderElectionProvider(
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

        bool acquired2 = await provider2.TryAcquireLeadershipAsync(
            "test-group",
            "participant-2",
            metadata,
            TimeSpan.FromMinutes(5));

        // Assert
        acquired2.ShouldBeTrue();

        LeaderInfo? leaderInfo = await provider2.GetCurrentLeaderAsync("test-group");
        leaderInfo.ShouldNotBeNull();
        leaderInfo.LeaderId.ShouldBe("participant-2");

        // Cleanup
        await provider2.ReleaseLeadershipAsync("test-group", "participant-2");
    }

    [Fact]
    public async Task UpdateHeartbeat_AsLeader_ShouldSucceed()
    {
        // Arrange
        if (!await IsAzuriteAvailableAsync())
            Assert.Fail("Azurite is not available");

        var options = new AzureBlobStorageLeaderElectionOptions
        {
            ConnectionString = connectionString,
            ContainerName = containerName,
            AutoCreateContainer = true
        };

        using var provider = new AzureBlobStorageLeaderElectionProvider(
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
        if (!await IsAzuriteAvailableAsync())
            Assert.Fail("Azurite is not available");

        var options = new AzureBlobStorageLeaderElectionOptions
        {
            ConnectionString = connectionString,
            ContainerName = containerName,
            AutoCreateContainer = true
        };

        using var provider = new AzureBlobStorageLeaderElectionProvider(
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
    public async Task IsLeader_WhenLeader_ShouldReturnTrue()
    {
        // Arrange
        if (!await IsAzuriteAvailableAsync())
            Assert.Fail("Azurite is not available");

        var options = new AzureBlobStorageLeaderElectionOptions
        {
            ConnectionString = connectionString,
            ContainerName = containerName,
            AutoCreateContainer = true
        };

        using var provider = new AzureBlobStorageLeaderElectionProvider(
            Options.Create(options),
            logger);

        var metadata = new Dictionary<string, string> { { "key", "value" } };

        await provider.TryAcquireLeadershipAsync(
            "test-group",
            "participant-1",
            metadata,
            TimeSpan.FromMinutes(5));

        // Act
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
        if (!await IsAzuriteAvailableAsync())
            Assert.Fail("Azurite is not available");

        AzureBlobStorageLeaderElectionOptions options = CreateOptions();
        using var leader = new AzureBlobStorageLeaderElectionProvider(Options.Create(options), logger);
        using var observer = new AzureBlobStorageLeaderElectionProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string> { { "key", "value" } };

        (await leader.TryAcquireLeadershipAsync("test-group", "participant-1", metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        (await observer.IsLeaderAsync("test-group", "participant-1")).ShouldBeTrue();

        // Act
        await leader.ReleaseLeadershipAsync("test-group", "participant-1");

        // Assert
        (await observer.GetCurrentLeaderAsync("test-group")).ShouldBeNull();
        (await observer.IsLeaderAsync("test-group", "participant-1")).ShouldBeFalse();
        (await leader.IsLeaderAsync("test-group", "participant-1")).ShouldBeFalse();

        // The blob no longer names the old leader.
        BlobDownloadResult blob = (await GetBlobClient("test-group").DownloadContentAsync()).Value;
        blob.Content.ToString().ShouldBe("{}");
        blob.Details.LeaseState.ShouldBe(LeaseState.Available);
    }

    [Fact]
    public async Task GetCurrentLeader_AfterLeaseExpires_ShouldReturnNull()
    {
        // Arrange
        if (!await IsAzuriteAvailableAsync())
            Assert.Fail("Azurite is not available");

        AzureBlobStorageLeaderElectionOptions options = CreateOptions();
        options.LeaseDuration = TimeSpan.FromSeconds(15);
        using var leader = new AzureBlobStorageLeaderElectionProvider(Options.Create(options), logger);
        using var observer = new AzureBlobStorageLeaderElectionProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string> { { "key", "value" } };

        (await leader.TryAcquireLeadershipAsync("test-group", "participant-1", metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        (await observer.GetCurrentLeaderAsync("test-group")).ShouldNotBeNull().LeaderId.ShouldBe("participant-1");

        // Act: no heartbeat, so the lease expires.
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(40);
        LeaderInfo? current;
        do
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            current = await observer.GetCurrentLeaderAsync("test-group");
        }
        while (current != null && DateTimeOffset.UtcNow < deadline);

        // Assert
        current.ShouldBeNull("the leader must not be reported after its lease expired");
        (await observer.IsLeaderAsync("test-group", "participant-1")).ShouldBeFalse();
        (await GetBlobClient("test-group").GetPropertiesAsync()).Value.LeaseState.ShouldBe(LeaseState.Expired);
    }

    [Fact]
    public async Task GetCurrentLeader_WhileLeaseIsBreaking_ShouldReturnLeader_AndNullOnceBroken()
    {
        // Arrange
        if (!await IsAzuriteAvailableAsync())
            Assert.Fail("Azurite is not available");

        AzureBlobStorageLeaderElectionOptions options = CreateOptions();
        using var leader = new AzureBlobStorageLeaderElectionProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string> { { "key", "value" } };

        (await leader.TryAcquireLeadershipAsync("test-group", "participant-1", metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        BlobLeaseClient leaseClient = GetBlobClient("test-group").GetBlobLeaseClient();

        // Act: start a break with a long break period. The lease is still held until it ends.
        await leaseClient.BreakAsync(TimeSpan.FromSeconds(50));

        // Assert
        (await GetBlobClient("test-group").GetPropertiesAsync()).Value.LeaseState.ShouldBe(LeaseState.Breaking);
        (await leader.GetCurrentLeaderAsync("test-group")).ShouldNotBeNull().LeaderId.ShouldBe("participant-1");
        (await leader.IsLeaderAsync("test-group", "participant-1")).ShouldBeTrue();

        // Act: break the lease at once.
        await leaseClient.BreakAsync(TimeSpan.Zero);

        // Assert
        (await GetBlobClient("test-group").GetPropertiesAsync()).Value.LeaseState.ShouldBe(LeaseState.Broken);
        (await leader.GetCurrentLeaderAsync("test-group")).ShouldBeNull();
        (await leader.IsLeaderAsync("test-group", "participant-1")).ShouldBeFalse();
    }

    [Fact]
    public async Task ReleaseLeadership_AfterLeaseWasLost_ShouldNotThrow()
    {
        // Arrange
        if (!await IsAzuriteAvailableAsync())
            Assert.Fail("Azurite is not available");

        AzureBlobStorageLeaderElectionOptions options = CreateOptions();
        using var leader = new AzureBlobStorageLeaderElectionProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string> { { "key", "value" } };

        (await leader.TryAcquireLeadershipAsync("test-group", "participant-1", metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();

        // Break the lease, then let another client take it, so the leader's lease ID is no longer valid.
        BlobLeaseClient otherLease = GetBlobClient("test-group").GetBlobLeaseClient();
        await otherLease.BreakAsync(TimeSpan.Zero);
        await otherLease.AcquireAsync(TimeSpan.FromSeconds(15));

        // Act: clearing the content and releasing the lease both fail; the release must still not throw.
        await Should.NotThrowAsync(() => leader.ReleaseLeadershipAsync("test-group", "participant-1"));

        // Assert: the content of the old leader is still there, but the other client holds the lease.
        (await GetBlobClient("test-group").GetPropertiesAsync()).Value.LeaseState.ShouldBe(LeaseState.Leased);
        await otherLease.ReleaseAsync();
        (await leader.GetCurrentLeaderAsync("test-group")).ShouldBeNull();
    }

    [Fact]
    public async Task UpdateHeartbeat_AfterLeaseWasBroken_ShouldReturnFalse_AndReportNoLeader()
    {
        // Arrange
        if (!await IsAzuriteAvailableAsync())
            Assert.Fail("Azurite is not available");

        AzureBlobStorageLeaderElectionOptions options = CreateOptions();
        using var leader = new AzureBlobStorageLeaderElectionProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string> { { "key", "value" } };

        (await leader.TryAcquireLeadershipAsync("test-group", "participant-1", metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        await GetBlobClient("test-group").GetBlobLeaseClient().BreakAsync(TimeSpan.Zero);

        // Act
        bool updated = await leader.UpdateHeartbeatAsync("test-group", "participant-1", metadata);

        // Assert: the lost lease is forgotten, so a second heartbeat does not try it again.
        updated.ShouldBeFalse();
        (await leader.UpdateHeartbeatAsync("test-group", "participant-1", metadata)).ShouldBeFalse();
        (await leader.IsLeaderAsync("test-group", "participant-1")).ShouldBeFalse();
        (await leader.TryAcquireLeadershipAsync("test-group", "participant-1", metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        await leader.ReleaseLeadershipAsync("test-group", "participant-1");
    }

    [Fact]
    public async Task ReleaseLeadership_WhenCanceled_KeepsTheLeaseSoThatALaterReleaseFreesTheGroup()
    {
        // Arrange
        if (!await IsAzuriteAvailableAsync())
            Assert.Fail("Azurite is not available");

        AzureBlobStorageLeaderElectionOptions options = CreateOptions();
        // An infinite lease never expires, so only the second release can free the group.
        options.LeaseDuration = TimeSpan.FromSeconds(-1);
        using var leader = new AzureBlobStorageLeaderElectionProvider(Options.Create(options), logger);
        using var challenger = new AzureBlobStorageLeaderElectionProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string> { { "key", "value" } };

        (await leader.TryAcquireLeadershipAsync("test-group", "participant-1", metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();

        // Act
        await Should.ThrowAsync<OperationCanceledException>(() =>
            leader.ReleaseLeadershipAsync("test-group", "participant-1", canceled.Token));

        // Assert: the canceled release did not release the lease, and a later release does.
        (await challenger.IsLeaderAsync("test-group", "participant-1")).ShouldBeTrue();
        await leader.ReleaseLeadershipAsync("test-group", "participant-1");
        (await challenger.GetCurrentLeaderAsync("test-group")).ShouldBeNull();
        (await challenger.TryAcquireLeadershipAsync("test-group", "participant-2", metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        await challenger.ReleaseLeadershipAsync("test-group", "participant-2");
    }

    [Fact]
    public async Task GetCurrentLeader_ForUnknownGroup_ShouldReturnNull_AndCreateNoBlob()
    {
        // Arrange
        if (!await IsAzuriteAvailableAsync())
            Assert.Fail("Azurite is not available");

        BlobContainerClient container = new BlobServiceClient(connectionString).GetBlobContainerClient(containerName);
        await container.CreateIfNotExistsAsync();
        using var observer = new AzureBlobStorageLeaderElectionProvider(Options.Create(CreateOptions()), logger);

        // Act & Assert
        (await observer.GetCurrentLeaderAsync("unknown-group")).ShouldBeNull();
        (await observer.IsLeaderAsync("unknown-group", "participant-1")).ShouldBeFalse();

        // A read has no side effect: the container has no blob.
        var blobs = new List<string>();
        await foreach (BlobItem blob in container.GetBlobsAsync())
            blobs.Add(blob.Name);
        blobs.ShouldBeEmpty();
    }

    [Fact]
    public async Task GetCurrentLeader_WhenContainerDoesNotExist_ShouldReturnNull_AndCreateNoContainer()
    {
        // Arrange
        if (!await IsAzuriteAvailableAsync())
            Assert.Fail("Azurite is not available");

        BlobContainerClient container = new BlobServiceClient(connectionString).GetBlobContainerClient(containerName);
        using var observer = new AzureBlobStorageLeaderElectionProvider(Options.Create(CreateOptions()), logger);

        // Act & Assert
        (await observer.GetCurrentLeaderAsync("unknown-group")).ShouldBeNull();
        (await observer.IsLeaderAsync("unknown-group", "participant-1")).ShouldBeFalse();
        ((bool)await container.ExistsAsync()).ShouldBeFalse("a read must not create the container");

        // An acquire still creates the container and the blob.
        var metadata = new Dictionary<string, string>();
        (await observer.TryAcquireLeadershipAsync("unknown-group", "participant-1", metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        (await observer.GetCurrentLeaderAsync("unknown-group")).ShouldNotBeNull().LeaderId.ShouldBe("participant-1");
        await observer.ReleaseLeadershipAsync("unknown-group", "participant-1");
    }

    [Fact]
    public async Task TryAcquireLeadership_AfterTheBlobWasDeleted_ShouldCreateItAgain()
    {
        // Arrange
        if (!await IsAzuriteAvailableAsync())
            Assert.Fail("Azurite is not available");

        using var provider = new AzureBlobStorageLeaderElectionProvider(Options.Create(CreateOptions()), logger);
        var metadata = new Dictionary<string, string>();
        (await provider.TryAcquireLeadershipAsync("test-group", "participant-1", metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        await provider.ReleaseLeadershipAsync("test-group", "participant-1");
        await GetBlobClient("test-group").DeleteAsync();

        // Act
        bool acquired = await provider.TryAcquireLeadershipAsync("test-group", "participant-2", metadata, TimeSpan.FromMinutes(5));

        // Assert
        acquired.ShouldBeTrue();
        (await provider.GetCurrentLeaderAsync("test-group")).ShouldNotBeNull().LeaderId.ShouldBe("participant-2");
        await provider.ReleaseLeadershipAsync("test-group", "participant-2");
    }

    [Fact]
    public async Task TryAcquireLeadership_ConcurrentlyOnANewGroup_ShouldElectExactlyOneLeader()
    {
        // Arrange
        if (!await IsAzuriteAvailableAsync())
            Assert.Fail("Azurite is not available");

        AzureBlobStorageLeaderElectionOptions options = CreateOptions();
        AzureBlobStorageLeaderElectionProvider[] providers = Enumerable.Range(0, 5)
            .Select(_ => new AzureBlobStorageLeaderElectionProvider(Options.Create(options), logger))
            .ToArray();
        var metadata = new Dictionary<string, string>();

        try
        {
            // Act: all participants find no blob, create it and acquire the lease at the same time.
            bool[] results = await Task.WhenAll(providers.Select((p, i) =>
                p.TryAcquireLeadershipAsync("new-group", $"participant-{i}", metadata, TimeSpan.FromMinutes(5))));

            // Assert
            results.Count(r => r).ShouldBe(1);
            int leaderIndex = Array.IndexOf(results, true);
            (await providers[0].GetCurrentLeaderAsync("new-group")).ShouldNotBeNull().LeaderId.ShouldBe($"participant-{leaderIndex}");
            await providers[leaderIndex].ReleaseLeadershipAsync("new-group", $"participant-{leaderIndex}");
        }
        finally
        {
            foreach (AzureBlobStorageLeaderElectionProvider provider in providers)
                provider.Dispose();
        }
    }

    [Fact]
    public async Task UpdateHeartbeatAndRelease_AfterTheBlobWasDeleted_ShouldReportTheLeaseAsLost()
    {
        // Arrange
        if (!await IsAzuriteAvailableAsync())
            Assert.Fail("Azurite is not available");

        using var leader = new AzureBlobStorageLeaderElectionProvider(Options.Create(CreateOptions()), logger);
        var metadata = new Dictionary<string, string>();
        (await leader.TryAcquireLeadershipAsync("test-group", "participant-1", metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();

        BlobClient blob = GetBlobClient("test-group");
        await blob.GetBlobLeaseClient().BreakAsync(TimeSpan.Zero);
        await blob.DeleteAsync();

        // Act & Assert: the heartbeat does not create the blob again, and reports the lease as lost.
        (await leader.UpdateHeartbeatAsync("test-group", "participant-1", metadata)).ShouldBeFalse();
        ((bool)await blob.ExistsAsync()).ShouldBeFalse();
        await Should.NotThrowAsync(() => leader.ReleaseLeadershipAsync("test-group", "participant-1"));
        (await leader.GetCurrentLeaderAsync("test-group")).ShouldBeNull();
    }

    [Fact]
    public async Task ReleaseLeadership_AfterTheBlobWasDeleted_ShouldNotThrow_AndForgetTheLease()
    {
        // Arrange
        if (!await IsAzuriteAvailableAsync())
            Assert.Fail("Azurite is not available");

        using var leader = new AzureBlobStorageLeaderElectionProvider(Options.Create(CreateOptions()), logger);
        var metadata = new Dictionary<string, string>();
        (await leader.TryAcquireLeadershipAsync("test-group", "participant-1", metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();

        BlobClient blob = GetBlobClient("test-group");
        await blob.GetBlobLeaseClient().BreakAsync(TimeSpan.Zero);
        await blob.DeleteAsync();

        // Act
        await Should.NotThrowAsync(() => leader.ReleaseLeadershipAsync("test-group", "participant-1"));

        // Assert: the release did not create the blob again, and the lease is forgotten.
        ((bool)await blob.ExistsAsync()).ShouldBeFalse();
        (await leader.UpdateHeartbeatAsync("test-group", "participant-1", metadata)).ShouldBeFalse();
        ((bool)await blob.ExistsAsync()).ShouldBeFalse();
    }

    [Theory]
    [InlineData(15)]
    [InlineData(-1)]
    public async Task TryAcquireLeadership_WhenAlreadyLeading_ShouldRenewAndRewriteTheLeaderData(int leaseSeconds)
    {
        // Arrange
        if (!await IsAzuriteAvailableAsync())
            Assert.Fail("Azurite is not available");

        AzureBlobStorageLeaderElectionOptions options = CreateOptions();
        options.LeaseDuration = TimeSpan.FromSeconds(leaseSeconds);
        using var leader = new AzureBlobStorageLeaderElectionProvider(Options.Create(options), logger);
        using var challenger = new AzureBlobStorageLeaderElectionProvider(Options.Create(options), logger);

        (await leader.TryAcquireLeadershipAsync("test-group", "participant-1",
            new Dictionary<string, string> { { "key", "first" } }, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        LeaderInfo first = (await challenger.GetCurrentLeaderAsync("test-group")).ShouldNotBeNull();
        await Task.Delay(TimeSpan.FromMilliseconds(50));

        // Act
        bool renewed = await leader.TryAcquireLeadershipAsync("test-group", "participant-1",
            new Dictionary<string, string> { { "key", "second" } }, TimeSpan.FromMinutes(5));

        // Assert
        renewed.ShouldBeTrue();
        LeaderInfo second = (await challenger.GetCurrentLeaderAsync("test-group")).ShouldNotBeNull();
        second.LeaderId.ShouldBe("participant-1");
        second.LeadershipAcquiredAt.ShouldBeGreaterThan(first.LeadershipAcquiredAt);
        second.LastHeartbeat.ShouldBeGreaterThan(first.LastHeartbeat);
        second.Metadata["key"].ShouldBe("second");
        (await challenger.TryAcquireLeadershipAsync("test-group", "participant-2",
            new Dictionary<string, string>(), TimeSpan.FromMinutes(5))).ShouldBeFalse();

        // The renewal kept the lease that the heartbeat and the release use.
        (await leader.UpdateHeartbeatAsync("test-group", "participant-1", new Dictionary<string, string>())).ShouldBeTrue();
        await leader.ReleaseLeadershipAsync("test-group", "participant-1");
        (await challenger.GetCurrentLeaderAsync("test-group")).ShouldBeNull();
    }

    [Fact]
    public async Task TryAcquireLeadership_WhenAlreadyLeading_ShouldExtendTheLease()
    {
        // Arrange
        if (!await IsAzuriteAvailableAsync())
            Assert.Fail("Azurite is not available");

        AzureBlobStorageLeaderElectionOptions options = CreateOptions();
        options.LeaseDuration = TimeSpan.FromSeconds(15);
        using var leader = new AzureBlobStorageLeaderElectionProvider(Options.Create(options), logger);
        using var challenger = new AzureBlobStorageLeaderElectionProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string>();
        (await leader.TryAcquireLeadershipAsync("test-group", "participant-1", metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();

        // Act: acquire again late in the first lease, then wait until after the first lease would have expired.
        await Task.Delay(TimeSpan.FromSeconds(10));
        (await leader.TryAcquireLeadershipAsync("test-group", "participant-1", metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        await Task.Delay(TimeSpan.FromSeconds(7));

        // Assert: the renewal extended the lease, so the leader still holds it.
        (await GetBlobClient("test-group").GetPropertiesAsync()).Value.LeaseState.ShouldBe(LeaseState.Leased);
        (await challenger.TryAcquireLeadershipAsync("test-group", "participant-2", metadata, TimeSpan.FromMinutes(5))).ShouldBeFalse();
        (await challenger.GetCurrentLeaderAsync("test-group")).ShouldNotBeNull().LeaderId.ShouldBe("participant-1");
        await leader.ReleaseLeadershipAsync("test-group", "participant-1");
    }

    [Fact]
    public async Task TryAcquireLeadership_ByAnotherParticipantOnTheSameInstance_ShouldNotTakeTheLease()
    {
        // Arrange
        if (!await IsAzuriteAvailableAsync())
            Assert.Fail("Azurite is not available");

        using var provider = new AzureBlobStorageLeaderElectionProvider(Options.Create(CreateOptions()), logger);
        var metadata = new Dictionary<string, string>();
        (await provider.TryAcquireLeadershipAsync("test-group", "participant-1", metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();

        // Act & Assert: the second participant cannot acquire, heartbeat or release with the lease of the first.
        (await provider.TryAcquireLeadershipAsync("test-group", "participant-2", metadata, TimeSpan.FromMinutes(5))).ShouldBeFalse();
        (await provider.UpdateHeartbeatAsync("test-group", "participant-2", metadata)).ShouldBeFalse();
        await provider.ReleaseLeadershipAsync("test-group", "participant-2");

        (await provider.GetCurrentLeaderAsync("test-group")).ShouldNotBeNull().LeaderId.ShouldBe("participant-1");
        (await GetBlobClient("test-group").GetPropertiesAsync()).Value.LeaseState.ShouldBe(LeaseState.Leased);
        (await provider.UpdateHeartbeatAsync("test-group", "participant-1", metadata)).ShouldBeTrue();

        // Once the first participant releases, the second can acquire.
        await provider.ReleaseLeadershipAsync("test-group", "participant-1");
        (await provider.TryAcquireLeadershipAsync("test-group", "participant-2", metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        (await provider.GetCurrentLeaderAsync("test-group")).ShouldNotBeNull().LeaderId.ShouldBe("participant-2");
        await provider.ReleaseLeadershipAsync("test-group", "participant-2");
    }

    [Fact]
    public async Task TryAcquireLeadership_AgainAfterTheLeaseWasBroken_ShouldAcquireANewLease()
    {
        // Arrange
        if (!await IsAzuriteAvailableAsync())
            Assert.Fail("Azurite is not available");

        using var leader = new AzureBlobStorageLeaderElectionProvider(Options.Create(CreateOptions()), logger);
        var metadata = new Dictionary<string, string>();
        (await leader.TryAcquireLeadershipAsync("test-group", "participant-1", metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        await GetBlobClient("test-group").GetBlobLeaseClient().BreakAsync(TimeSpan.Zero);

        // Act: the renewal fails, and a normal acquire takes the free lease.
        bool acquired = await leader.TryAcquireLeadershipAsync("test-group", "participant-1", metadata, TimeSpan.FromMinutes(5));

        // Assert: the new lease is stored, so the heartbeat and the release use it.
        acquired.ShouldBeTrue();
        (await leader.UpdateHeartbeatAsync("test-group", "participant-1", metadata)).ShouldBeTrue();
        await leader.ReleaseLeadershipAsync("test-group", "participant-1");
        (await GetBlobClient("test-group").GetPropertiesAsync()).Value.LeaseState.ShouldBe(LeaseState.Available);
    }

    [Fact]
    public async Task TryAcquireLeadership_AgainAfterAnotherParticipantTookTheLease_ShouldReturnFalse_AndForgetTheOldLease()
    {
        // Arrange
        if (!await IsAzuriteAvailableAsync())
            Assert.Fail("Azurite is not available");

        using var leader = new AzureBlobStorageLeaderElectionProvider(Options.Create(CreateOptions()), logger);
        using var challenger = new AzureBlobStorageLeaderElectionProvider(Options.Create(CreateOptions()), logger);
        var metadata = new Dictionary<string, string>();
        (await leader.TryAcquireLeadershipAsync("test-group", "participant-1", metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        await GetBlobClient("test-group").GetBlobLeaseClient().BreakAsync(TimeSpan.Zero);
        (await challenger.TryAcquireLeadershipAsync("test-group", "participant-2", metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();

        // Act
        bool acquired = await leader.TryAcquireLeadershipAsync("test-group", "participant-1", metadata, TimeSpan.FromMinutes(5));

        // Assert: the old leader neither renewed nor overwrote the data of the new leader.
        acquired.ShouldBeFalse();
        (await challenger.GetCurrentLeaderAsync("test-group")).ShouldNotBeNull().LeaderId.ShouldBe("participant-2");
        (await leader.UpdateHeartbeatAsync("test-group", "participant-1", metadata)).ShouldBeFalse();
        (await challenger.UpdateHeartbeatAsync("test-group", "participant-2", metadata)).ShouldBeTrue();
        await challenger.ReleaseLeadershipAsync("test-group", "participant-2");
    }

    [Fact]
    public async Task TryAcquireLeadership_AgainAfterTheBlobWasDeleted_ShouldCreateItAndAcquireANewLease()
    {
        // Arrange
        if (!await IsAzuriteAvailableAsync())
            Assert.Fail("Azurite is not available");

        using var leader = new AzureBlobStorageLeaderElectionProvider(Options.Create(CreateOptions()), logger);
        var metadata = new Dictionary<string, string>();
        (await leader.TryAcquireLeadershipAsync("test-group", "participant-1", metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        BlobClient blob = GetBlobClient("test-group");
        await blob.GetBlobLeaseClient().BreakAsync(TimeSpan.Zero);
        await blob.DeleteAsync();

        // Act
        bool acquired = await leader.TryAcquireLeadershipAsync("test-group", "participant-1", metadata, TimeSpan.FromMinutes(5));

        // Assert
        acquired.ShouldBeTrue();
        (await blob.GetPropertiesAsync()).Value.LeaseState.ShouldBe(LeaseState.Leased);
        (await leader.GetCurrentLeaderAsync("test-group")).ShouldNotBeNull().LeaderId.ShouldBe("participant-1");
        await leader.ReleaseLeadershipAsync("test-group", "participant-1");
    }

    [Fact]
    public async Task TryAcquireLeadership_AgainWhenCanceled_ShouldThrow_AndKeepTheLease()
    {
        // Arrange
        if (!await IsAzuriteAvailableAsync())
            Assert.Fail("Azurite is not available");

        using var leader = new AzureBlobStorageLeaderElectionProvider(Options.Create(CreateOptions()), logger);
        var metadata = new Dictionary<string, string>();
        (await leader.TryAcquireLeadershipAsync("test-group", "participant-1", metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();

        // Act
        await Should.ThrowAsync<OperationCanceledException>(() =>
            leader.TryAcquireLeadershipAsync("test-group", "participant-1", metadata, TimeSpan.FromMinutes(5), canceled.Token));

        // Assert: the lease ID is kept, so the heartbeat and the release still work.
        (await leader.UpdateHeartbeatAsync("test-group", "participant-1", metadata)).ShouldBeTrue();
        await leader.ReleaseLeadershipAsync("test-group", "participant-1");
        (await leader.GetCurrentLeaderAsync("test-group")).ShouldBeNull();
    }

    // Integration test pattern for leader election:
    // This test demonstrates the recommended approach for testing leader election services.
    // It relies on StartAsync() to trigger automatic leadership acquisition (as in production),
    // then uses the IsLeader property to verify the outcome. This approach is preferred over
    // manually calling TryAcquireLeadershipAsync() because:
    // 1. It tests the real-world usage pattern where services automatically participate in elections
    // 2. It verifies the full service lifecycle including background heartbeat management
    // 3. It validates that the IsLeader property correctly reflects the leadership state
    // 4. It ensures proper timing and asynchronous behavior of the election process
    [Fact]
    public async Task AzureBlobStorage_LeaderElection_ShouldWork()
    {
        // Arrange
        if (!await IsAzuriteAvailableAsync())
            Assert.Fail("Azurite is not available");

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

    private static IHost CreateHost(string participantId)
    {
        return Host.CreateDefaultBuilder()
            .ConfigureServices(services =>
            {
                services.AddLogging(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Warning));
                services.AddAzureBlobStorageLeaderElection(connectionString, options =>
                {
                    options.ElectionGroup = "integration-test";
                    options.ParticipantId = participantId;
                    options.HeartbeatInterval = TimeSpan.FromSeconds(5);
                });
            })
            .Build();
    }

    private AzureBlobStorageLeaderElectionOptions CreateOptions() => new()
    {
        ConnectionString = connectionString,
        ContainerName = containerName,
        AutoCreateContainer = true
    };

    private BlobClient GetBlobClient(string electionGroup) =>
        new BlobServiceClient(connectionString)
            .GetBlobContainerClient(containerName)
            .GetBlobClient($"{electionGroup}.json");

    private static async Task<bool> IsAzuriteAvailableAsync()
    {
        try
        {
            var options = new AzureBlobStorageLeaderElectionOptions
            {
                ConnectionString = connectionString,
                ContainerName = "health-check",
                AutoCreateContainer = true
            };

            ILoggerFactory loggerFactory = LoggerFactory.Create(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Warning));
            using var provider = new AzureBlobStorageLeaderElectionProvider(
                Options.Create(options),
                loggerFactory.CreateLogger<AzureBlobStorageLeaderElectionProvider>());

            return await provider.HealthCheckAsync();
        }
        catch
        {
            return false;
        }
    }
}

