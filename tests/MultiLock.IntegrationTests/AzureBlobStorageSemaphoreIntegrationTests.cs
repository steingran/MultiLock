using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiLock.AzureBlobStorage;
using Shouldly;
using Xunit;

namespace MultiLock.IntegrationTests;

[Collection("AzureBlobStorage")]
public class AzureBlobStorageSemaphoreIntegrationTests : IAsyncLifetime
{
    private static readonly string ConnectionString =
        Environment.GetEnvironmentVariable("MULTILOCK_AZURITE_CONNECTION")
        ?? "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;BlobEndpoint=http://127.0.0.1:10000/devstoreaccount1;";
    private readonly ILoggerFactory loggerFactory;
    private readonly ILogger<AzureBlobStorageSemaphoreProvider> logger;
    private readonly string containerName;

    public AzureBlobStorageSemaphoreIntegrationTests()
    {
        loggerFactory = LoggerFactory.Create(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Warning));
        logger = loggerFactory.CreateLogger<AzureBlobStorageSemaphoreProvider>();
        containerName = $"test-semaphore-{Guid.NewGuid():N}";
    }

    public async Task InitializeAsync()
    {
        if (!await IsAzuriteAvailableAsync())
            throw new InvalidOperationException("Azurite is not available. Make sure Azurite is running on localhost:10000");
    }

    public Task DisposeAsync()
    {
        loggerFactory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task HealthCheck_WithAzurite_ShouldReturnTrue()
    {
        // Arrange
        var options = CreateOptions();
        using var provider = new AzureBlobStorageSemaphoreProvider(Options.Create(options), logger);

        // Act
        bool isHealthy = await provider.HealthCheckAsync();

        // Assert
        isHealthy.ShouldBeTrue();
    }

    [Fact]
    public async Task TryAcquireAsync_WhenSemaphoreEmpty_ShouldSucceed()
    {
        // Arrange
        var options = CreateOptions();
        using var provider = new AzureBlobStorageSemaphoreProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string> { { "test", "value" } };

        // Act
        bool acquired = await provider.TryAcquireAsync("test-semaphore", "holder-1", 3, metadata, TimeSpan.FromMinutes(5));

        // Assert
        acquired.ShouldBeTrue();
    }

    [Fact]
    public async Task TryAcquireAsync_WhenSemaphoreFull_ShouldFail()
    {
        // Arrange
        var options = CreateOptions();
        using var provider = new AzureBlobStorageSemaphoreProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string>();
        const int maxCount = 2;

        (await provider.TryAcquireAsync("test-semaphore", "holder-1", maxCount, metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue("holder-1 should acquire");
        (await provider.TryAcquireAsync("test-semaphore", "holder-2", maxCount, metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue("holder-2 should acquire");

        // Act
        bool acquired = await provider.TryAcquireAsync("test-semaphore", "holder-3", maxCount, metadata, TimeSpan.FromMinutes(5));

        // Assert
        acquired.ShouldBeFalse();
    }

    [Fact]
    public async Task TryAcquireAsync_WhenHolderAlreadyHasSlot_ShouldRenew()
    {
        // Arrange
        var options = CreateOptions();
        using var provider = new AzureBlobStorageSemaphoreProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string> { { "key", "value" } };

        await provider.TryAcquireAsync("test-semaphore", "holder-1", 3, metadata, TimeSpan.FromMinutes(5));

        // Act
        bool acquired = await provider.TryAcquireAsync("test-semaphore", "holder-1", 3, metadata, TimeSpan.FromMinutes(5));

        // Assert
        acquired.ShouldBeTrue();
        int count = await provider.GetCurrentCountAsync("test-semaphore", TimeSpan.FromMinutes(5));
        count.ShouldBe(1);
    }

    [Fact]
    public async Task ReleaseAsync_ShouldAllowNewHolder()
    {
        // Arrange
        var options = CreateOptions();
        using var provider = new AzureBlobStorageSemaphoreProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string>();
        const int maxCount = 1;

        (await provider.TryAcquireAsync("test-semaphore", "holder-1", maxCount, metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue("holder-1 should acquire");

        // Act
        await provider.ReleaseAsync("test-semaphore", "holder-1");
        bool acquired = await provider.TryAcquireAsync("test-semaphore", "holder-2", maxCount, metadata, TimeSpan.FromMinutes(5));

        // Assert
        acquired.ShouldBeTrue();
    }

    [Fact]
    public async Task GetCurrentCountAsync_ShouldReturnCorrectCount()
    {
        // Arrange
        var options = CreateOptions();
        using var provider = new AzureBlobStorageSemaphoreProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string>();

        (await provider.TryAcquireAsync("test-semaphore", "holder-1", 5, metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue("holder-1 should acquire");
        (await provider.TryAcquireAsync("test-semaphore", "holder-2", 5, metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue("holder-2 should acquire");

        // Act
        int count = await provider.GetCurrentCountAsync("test-semaphore", TimeSpan.FromMinutes(5));

        // Assert
        count.ShouldBe(2);
    }

    [Fact]
    public async Task IsHoldingAsync_ShouldReturnCorrectStatus()
    {
        // Arrange
        var options = CreateOptions();
        using var provider = new AzureBlobStorageSemaphoreProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string>();

        // Act
        bool isHoldingBefore = await provider.IsHoldingAsync("test-semaphore", "holder-1");
        (await provider.TryAcquireAsync("test-semaphore", "holder-1", 3, metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue("should acquire");
        bool isHoldingAfter = await provider.IsHoldingAsync("test-semaphore", "holder-1");

        // Assert
        isHoldingBefore.ShouldBeFalse();
        isHoldingAfter.ShouldBeTrue();
    }

    [Fact]
    public async Task TryAcquireWithFencingTokenAsync_ShouldIssueIncreasingTokens()
    {
        // Two provider instances stand for two processes that use the same container.
        var options = CreateOptions();
        using var provider1 = new AzureBlobStorageSemaphoreProvider(Options.Create(options), logger);
        using var provider2 = new AzureBlobStorageSemaphoreProvider(Options.Create(options), logger);

        await FencingTokenScenario.ShouldIssueIncreasingTokensAsync(provider1, provider2, "fencing-semaphore");
    }

    [Fact]
    public async Task TryAcquireWithFencingTokenAsync_ConcurrentAcquirers_ShouldGetDistinctTokens()
    {
        // Arrange: several processes acquire at the same time, so that their conditional writes
        // of the counter blob and of the holders blob conflict.
        const int holders = 8;
        const string semaphore = "fencing-concurrent";
        var options = CreateOptions();
        var metadata = new Dictionary<string, string>();
        var providers = Enumerable.Range(0, holders)
            .Select(_ => new AzureBlobStorageSemaphoreProvider(Options.Create(options), logger))
            .ToList();

        try
        {
            // Act
            SemaphoreAcquireResult[] results = await Task.WhenAll(providers.Select((provider, i) => Task.Run(() =>
                provider.TryAcquireWithFencingTokenAsync(semaphore, $"holder-{i}", holders, metadata, TimeSpan.FromMinutes(5)))));

            // Assert: a caller can use all its attempts on conflicts and not acquire, which is
            // permitted. Each caller that acquired has its own token, and a caller that comes
            // later gets a larger token than all of them.
            List<long> tokens = results.Where(r => r.Acquired).Select(r => r.FencingToken.ShouldNotBeNull()).ToList();
            tokens.ShouldNotBeEmpty();
            tokens.Distinct().Count().ShouldBe(tokens.Count);
            results.Where(r => !r.Acquired).ShouldAllBe(r => r.FencingToken == null);

            IReadOnlyList<SemaphoreHolder> stored = await providers[0].GetHoldersAsync(semaphore);
            stored.Select(h => h.FencingToken).Order().ShouldBe(tokens.Order().Cast<long?>());

            await providers[0].ReleaseAsync(semaphore, stored[0].HolderId);
            SemaphoreAcquireResult later = await providers[0].TryAcquireWithFencingTokenAsync(
                semaphore, "late-holder", holders, metadata, TimeSpan.FromMinutes(5));
            later.FencingToken.ShouldNotBeNull().ShouldBeGreaterThan(tokens.Max());
        }
        finally
        {
            foreach (AzureBlobStorageSemaphoreProvider provider in providers)
                provider.Dispose();
        }
    }

    [Fact]
    public async Task TryAcquireWithFencingTokenAsync_HolderFromEarlierVersion_ShouldHaveNoTokenUntilAcquiredAgain()
    {
        // Arrange: a holders blob in the format of version 2.1.0, which stored no fencing token
        // and had no counter blob.
        const string semaphore = "fencing-old-format";
        var options = CreateOptions();
        var metadata = new Dictionary<string, string>();
        using var provider = new AzureBlobStorageSemaphoreProvider(Options.Create(options), logger);

        var containerClient = new Azure.Storage.Blobs.BlobContainerClient(ConnectionString, containerName);
        await containerClient.CreateIfNotExistsAsync();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string oldJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            Holders = new[]
            {
                new { HolderId = "old-holder", AcquiredAt = now, LastHeartbeat = now, Metadata = new Dictionary<string, string>() }
            }
        });
        await containerClient.GetBlobClient($"{semaphore}.json").UploadAsync(BinaryData.FromString(oldJson), overwrite: true);

        // Act
        SemaphoreAcquireResult renewal = await provider.TryAcquireWithFencingTokenAsync(
            semaphore, "old-holder", 2, metadata, TimeSpan.FromMinutes(5));
        SemaphoreAcquireResult newHolder = await provider.TryAcquireWithFencingTokenAsync(
            semaphore, "new-holder", 2, metadata, TimeSpan.FromMinutes(5));
        IReadOnlyList<SemaphoreHolder> holders = await provider.GetHoldersAsync(semaphore);
        await provider.ReleaseAsync(semaphore, "old-holder");
        SemaphoreAcquireResult oldHolderAgain = await provider.TryAcquireWithFencingTokenAsync(
            semaphore, "old-holder", 2, metadata, TimeSpan.FromMinutes(5));

        // Assert: the old holder is renewed without an invented token. New acquisitions get tokens.
        renewal.ShouldBe(SemaphoreAcquireResult.Success(null));
        long newToken = newHolder.FencingToken.ShouldNotBeNull();
        holders.Single(h => h.HolderId == "old-holder").FencingToken.ShouldBeNull();
        holders.Single(h => h.HolderId == "new-holder").FencingToken.ShouldBe(newToken);
        oldHolderAgain.FencingToken.ShouldNotBeNull().ShouldBeGreaterThan(newToken);
    }

    [Fact]
    public async Task TryAcquireWithFencingTokenAsync_WhenCounterBlobIsNotANumber_ShouldAcquireWithoutToken()
    {
        // Arrange
        const string semaphore = "fencing-corrupt-counter";
        var options = CreateOptions();
        var metadata = new Dictionary<string, string>();
        using var provider = new AzureBlobStorageSemaphoreProvider(Options.Create(options), logger);

        var containerClient = new Azure.Storage.Blobs.BlobContainerClient(ConnectionString, containerName);
        await containerClient.CreateIfNotExistsAsync();
        Azure.Storage.Blobs.BlobClient counterBlob = containerClient.GetBlobClient($"{semaphore}.fencing-token");
        await counterBlob.UploadAsync(BinaryData.FromString("not a number"), overwrite: true);

        // Act
        SemaphoreAcquireResult result = await provider.TryAcquireWithFencingTokenAsync(
            semaphore, "holder-1", 1, metadata, TimeSpan.FromMinutes(5));

        // Assert: the semaphore continues to work, no token is invented, the blob is not replaced.
        result.ShouldBe(SemaphoreAcquireResult.Success(null));
        (await counterBlob.DownloadContentAsync()).Value.Content.ToString().ShouldBe("not a number");
    }

    private AzureBlobStorageSemaphoreOptions CreateOptions() => new()
    {
        ConnectionString = ConnectionString,
        ContainerName = containerName,
        AutoCreateContainer = true,
        MaxRetryAttempts = 5
    };

    private async Task<bool> IsAzuriteAvailableAsync()
    {
        try
        {
            var options = CreateOptions();
            using var provider = new AzureBlobStorageSemaphoreProvider(Options.Create(options), logger);
            return await provider.HealthCheckAsync();
        }
        catch
        {
            return false;
        }
    }
}

