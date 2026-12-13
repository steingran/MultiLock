using System.Text.Json;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Options;
using MultiLock.AzureBlobStorage;
using MultiLock.ConformanceTests.Infrastructure;
using MultiLock.Exceptions;
using Shouldly;
using Xunit;

namespace MultiLock.ConformanceTests.Providers.AzureBlobStorage;

/// <summary>
/// Checks what the Azure Blob Storage semaphore provider leaves in the container (issue #234), and
/// the move from the counter blob for each name of earlier versions to the shared counter blobs.
/// </summary>
/// <remarks>
/// These tests have no <c>Category=Conformance</c> trait on purpose: they also run in the main test
/// job, which collects code coverage, and cover the branches that the internal test hooks reach.
/// </remarks>
[Collection(AzureBlobStorageBackend.Collection)]
public sealed class AzureBlobStorageSemaphoreStorageTests(AzureBlobStorageBackend backend)
{
    private static readonly TimeSpan slotTimeout = TimeSpan.FromMinutes(5);
    private static readonly Dictionary<string, string> metadata = new();

    private readonly string containerName = $"storage-{Guid.NewGuid():N}";

    [Fact]
    public async Task ReleasedName_ShouldLeaveNoBlobForTheName()
    {
        using AzureBlobStorageSemaphoreProvider provider = CreateProvider();
        string name = Names.Unique("released");

        (await provider.TryAcquireWithFencingTokenAsync(name, "holder-1", 2, metadata, slotTimeout)).Acquired.ShouldBeTrue();
        (await provider.TryAcquireWithFencingTokenAsync(name, "holder-2", 2, metadata, slotTimeout)).Acquired.ShouldBeTrue();
        (await provider.UpdateHeartbeatAsync(name, "holder-1", metadata)).ShouldBeTrue();
        (await ListBlobsAsync(name + ".")).ShouldBe(new[] { name + ".json" });

        await provider.ReleaseAsync(name, "holder-1");
        (await ListBlobsAsync(name + ".")).ShouldBe(new[] { name + ".json" }, ignoreOrder: false, customMessage: "one holder is still there");

        await provider.ReleaseAsync(name, "holder-2");
        (await ListBlobsAsync(name + ".")).ShouldBeEmpty();

        // Queries, heartbeats and releases of a name that is not in use do not create a blob.
        (await provider.GetCurrentCountAsync(name, slotTimeout)).ShouldBe(0);
        (await provider.GetHoldersAsync(name)).ShouldBeEmpty();
        (await provider.IsHoldingAsync(name, "holder-1")).ShouldBeFalse();
        (await provider.UpdateHeartbeatAsync(name, "holder-1", metadata)).ShouldBeFalse();
        await provider.ReleaseAsync(name, "holder-1");
        (await ListBlobsAsync(name + ".")).ShouldBeEmpty();
    }

    [Fact]
    public async Task ManyNames_ShouldLeaveOnlyTheSharedCounterBlobs()
    {
        using AzureBlobStorageSemaphoreProvider provider = CreateProvider();
        const int names = 40;

        for (int i = 0; i < names; i++)
        {
            string name = $"orders.{i}";
            (await provider.TryAcquireWithFencingTokenAsync(name, "holder", 1, metadata, slotTimeout)).Acquired.ShouldBeTrue();
            await provider.ReleaseAsync(name, "holder");
        }

        List<string> blobs = await ListBlobsAsync(prefix: null);
        blobs.ShouldAllBe(b => b.StartsWith("fencing-token-buckets/"));
        blobs.Count.ShouldBeLessThanOrEqualTo(Math.Min(names, AzureBlobStorageSemaphoreProvider.FencingTokenBucketCount));
    }

    [Fact]
    public async Task ExpiredHolder_ShouldNotKeepTheBlobAfterTheNextHolderReleased()
    {
        using AzureBlobStorageSemaphoreProvider provider = CreateProvider();
        string name = Names.Unique("expired");
        await GetContainerClient().CreateIfNotExistsAsync();
        DateTimeOffset longAgo = DateTimeOffset.UtcNow.AddHours(-1);
        string json = JsonSerializer.Serialize(new
        {
            Holders = new[]
            {
                new { HolderId = "crashed", AcquiredAt = longAgo, LastHeartbeat = longAgo, Metadata = new Dictionary<string, string>(), FencingToken = 7L }
            }
        });
        await GetContainerClient().GetBlobClient($"{name}.json").UploadAsync(BinaryData.FromString(json));

        (await provider.TryAcquireWithFencingTokenAsync(name, "holder", 1, metadata, slotTimeout)).Acquired.ShouldBeTrue();
        await provider.ReleaseAsync(name, "holder");

        (await ListBlobsAsync(name + ".")).ShouldBeEmpty();
    }

    [Fact]
    public async Task HoldersBlobDeletedBetweenReadAndWrite_ShouldRetryAndIssueALargerToken()
    {
        // Another process acquires and releases the name between the read of the holders blob and
        // its write. The release deletes the blob, so the write of the first process fails, and its
        // next attempt must get a token that is larger than the token of the other process.
        using AzureBlobStorageSemaphoreProvider provider = CreateProvider();
        using AzureBlobStorageSemaphoreProvider other = CreateProvider();
        string name = Names.Unique("deleted");
        long? otherToken = null;

        provider.BeforeHoldersWriteHook = async (_, cancellationToken) =>
        {
            if (otherToken != null)
                return;

            SemaphoreAcquireResult result = await other.TryAcquireWithFencingTokenAsync(name, "other", 1, metadata, slotTimeout, cancellationToken);
            otherToken = result.FencingToken.ShouldNotBeNull();
            await other.ReleaseAsync(name, "other", cancellationToken);
            (await ListBlobsAsync(name + ".")).ShouldBeEmpty();
        };

        SemaphoreAcquireResult acquired = await provider.TryAcquireWithFencingTokenAsync(name, "holder", 1, metadata, slotTimeout);

        acquired.Acquired.ShouldBeTrue();
        acquired.FencingToken.ShouldNotBeNull().ShouldBeGreaterThan(otherToken.ShouldNotBeNull());
        (await provider.GetHoldersAsync(name)).ShouldHaveSingleItem().HolderId.ShouldBe("holder");
    }

    [Fact]
    public async Task OldCounterBlob_ShouldRaiseTheBucketAndThenBeDeleted()
    {
        using AzureBlobStorageSemaphoreProvider provider = CreateProvider();
        string name = Names.Unique("upgrade");
        BlobClient oldBlob = await CreateOldCounterAsync(name, 1000);

        SemaphoreAcquireResult first = await provider.TryAcquireWithFencingTokenAsync(name, "holder", 1, metadata, slotTimeout);

        first.FencingToken.ShouldNotBeNull().ShouldBeGreaterThan(1000);
        (await oldBlob.ExistsAsync()).Value.ShouldBeFalse();
        (await ReadBucketAsync(name)).ShouldBe(first.FencingToken!.Value);

        await provider.ReleaseAsync(name, "holder");
        SemaphoreAcquireResult second = await provider.TryAcquireWithFencingTokenAsync(name, "holder", 1, metadata, slotTimeout);
        second.FencingToken.ShouldNotBeNull().ShouldBeGreaterThan(first.FencingToken.Value);

        await provider.ReleaseAsync(name, "holder");
        (await ListBlobsAsync(name + ".")).ShouldBeEmpty();
    }

    [Fact]
    public async Task OldCounterBlob_SmallerThanTheBucket_ShouldNotLowerTheBucket()
    {
        using AzureBlobStorageSemaphoreProvider provider = CreateProvider();
        string name = Names.Unique("upgrade-low");
        await GetContainerClient().CreateIfNotExistsAsync();
        await GetContainerClient().GetBlobClient(AzureBlobStorageSemaphoreProvider.GetFencingTokenBucketBlobName(name))
            .UploadAsync(BinaryData.FromString("5000"), overwrite: true);
        BlobClient oldBlob = await CreateOldCounterAsync(name, 10);

        SemaphoreAcquireResult acquired = await provider.TryAcquireWithFencingTokenAsync(name, "holder", 1, metadata, slotTimeout);

        acquired.FencingToken.ShouldBe(5001);
        (await oldBlob.ExistsAsync()).Value.ShouldBeFalse();
    }

    [Fact]
    public async Task StopBetweenBucketWriteAndOldCounterDelete_ShouldKeepTokensIncreasing()
    {
        // The process stops after it raised the bucket and before it deleted the old counter.
        using AzureBlobStorageSemaphoreProvider crashing = CreateProvider();
        using AzureBlobStorageSemaphoreProvider provider = CreateProvider();
        string name = Names.Unique("upgrade-crash");
        BlobClient oldBlob = await CreateOldCounterAsync(name, 1000);
        crashing.BeforeOldCounterDeleteHook = (_, _) => throw new InvalidOperationException("The process stops here.");

        await Should.ThrowAsync<SemaphoreProviderException>(() =>
            crashing.TryAcquireWithFencingTokenAsync(name, "crashing", 1, metadata, slotTimeout));

        (await oldBlob.ExistsAsync()).Value.ShouldBeTrue("the old counter is deleted only after the bucket was raised");
        long raisedBucket = await ReadBucketAsync(name);
        raisedBucket.ShouldBeGreaterThan(1000);
        (await ListBlobsAsync(name + ".json")).ShouldBeEmpty("the acquisition that failed leaves no holders blob");

        SemaphoreAcquireResult acquired = await provider.TryAcquireWithFencingTokenAsync(name, "holder", 1, metadata, slotTimeout);

        acquired.FencingToken.ShouldNotBeNull().ShouldBeGreaterThan(raisedBucket);
        (await oldBlob.ExistsAsync()).Value.ShouldBeFalse();
    }

    [Fact]
    public async Task OldCounterChangedBeforeDelete_ShouldKeepItAndUseItsValueNextTime()
    {
        // A process with an earlier version increments the old counter while a process with this
        // version moves it. The conditional delete fails, and the next acquisition uses the new value.
        using AzureBlobStorageSemaphoreProvider provider = CreateProvider();
        string name = Names.Unique("upgrade-changed");
        BlobClient oldBlob = await CreateOldCounterAsync(name, 1000);
        provider.BeforeOldCounterDeleteHook = async (_, cancellationToken) =>
        {
            provider.BeforeOldCounterDeleteHook = null;
            await oldBlob.UploadAsync(BinaryData.FromString("2000"), overwrite: true, cancellationToken);
        };

        SemaphoreAcquireResult first = await provider.TryAcquireWithFencingTokenAsync(name, "holder", 1, metadata, slotTimeout);
        first.FencingToken.ShouldNotBeNull().ShouldBeGreaterThan(1000);
        (await oldBlob.DownloadContentAsync()).Value.Content.ToString().ShouldBe("2000");

        await provider.ReleaseAsync(name, "holder");
        SemaphoreAcquireResult second = await provider.TryAcquireWithFencingTokenAsync(name, "holder", 1, metadata, slotTimeout);

        second.FencingToken.ShouldNotBeNull().ShouldBeGreaterThan(2000);
        (await oldBlob.ExistsAsync()).Value.ShouldBeFalse();
    }

    [Fact]
    public async Task BucketCounterThatIsNotANumber_ShouldGiveNoTokenAndStayAsItIs()
    {
        using AzureBlobStorageSemaphoreProvider provider = CreateProvider();
        string name = Names.Unique("corrupt-bucket");
        await GetContainerClient().CreateIfNotExistsAsync();
        BlobClient bucketBlob = GetContainerClient().GetBlobClient(AzureBlobStorageSemaphoreProvider.GetFencingTokenBucketBlobName(name));
        await bucketBlob.UploadAsync(BinaryData.FromString("not a number"), overwrite: true);

        SemaphoreAcquireResult result = await provider.TryAcquireWithFencingTokenAsync(name, "holder", 1, metadata, slotTimeout);

        result.ShouldBe(SemaphoreAcquireResult.Success(null));
        (await bucketBlob.DownloadContentAsync()).Value.Content.ToString().ShouldBe("not a number");
    }

    [Fact]
    public async Task ReleaseOfAnEmptyHoldersBlob_ShouldDeleteIt()
    {
        // An acquisition that stopped after it created the empty holders blob leaves that blob.
        using AzureBlobStorageSemaphoreProvider provider = CreateProvider();
        string name = Names.Unique("empty");
        await GetContainerClient().CreateIfNotExistsAsync();
        await GetContainerClient().GetBlobClient($"{name}.json").UploadAsync(BinaryData.FromString("{\"Holders\":[]}"));

        await provider.ReleaseAsync(name, "holder");

        (await ListBlobsAsync(name + ".")).ShouldBeEmpty();
    }

    [Fact]
    public async Task NamesInTheSameBucket_ShouldGetIncreasingTokensWhenTheyAcquireAtTheSameTime()
    {
        // Find two names that share a counter blob.
        string first = Names.Unique("bucket");
        int bucket = AzureBlobStorageSemaphoreProvider.GetFencingTokenBucket(first);
        string second = Enumerable.Range(0, 100_000).Select(i => $"{first}.{i}")
            .First(n => AzureBlobStorageSemaphoreProvider.GetFencingTokenBucket(n) == bucket);

        var providers = Enumerable.Range(0, 4).Select(_ => CreateProvider()).ToList();
        try
        {
            var lastTokens = new Dictionary<string, long> { [first] = 0, [second] = 0 };
            for (int round = 0; round < 5; round++)
            {
                SemaphoreAcquireResult[] results = await Task.WhenAll(providers.Select((provider, i) => Task.Run(() =>
                    provider.TryAcquireWithFencingTokenAsync(i % 2 == 0 ? first : second, $"holder-{i}", 1, metadata, slotTimeout))));

                // A caller can use all its attempts on conflicts and not acquire, which is permitted.
                foreach (string name in new[] { first, second })
                {
                    IReadOnlyList<SemaphoreHolder> holders = await providers[0].GetHoldersAsync(name);
                    holders.Count.ShouldBeLessThanOrEqualTo(1);
                    foreach (SemaphoreHolder holder in holders)
                    {
                        long token = holder.FencingToken.ShouldNotBeNull();
                        token.ShouldBeGreaterThan(lastTokens[name]);
                        lastTokens[name] = token;
                        await providers[0].ReleaseAsync(name, holder.HolderId);
                    }
                }

                results.Count(r => r.Acquired).ShouldBeInRange(1, 2);
            }
        }
        finally
        {
            foreach (AzureBlobStorageSemaphoreProvider provider in providers)
                provider.Dispose();
        }
    }

    private AzureBlobStorageSemaphoreProvider CreateProvider() =>
        new(
            Options.Create(new AzureBlobStorageSemaphoreOptions
            {
                ConnectionString = backend.ConnectionString,
                ContainerName = containerName,
                MaxRetryAttempts = 10
            }),
            TestLogging.For<AzureBlobStorageSemaphoreProvider>());

    private BlobContainerClient GetContainerClient() => new(backend.ConnectionString, containerName);

    private async Task<BlobClient> CreateOldCounterAsync(string name, long value)
    {
        await GetContainerClient().CreateIfNotExistsAsync();
        BlobClient oldBlob = GetContainerClient().GetBlobClient(AzureBlobStorageSemaphoreProvider.GetOldFencingTokenBlobName(name));
        await oldBlob.UploadAsync(BinaryData.FromString(value.ToString(System.Globalization.CultureInfo.InvariantCulture)), overwrite: true);
        return oldBlob;
    }

    private async Task<long> ReadBucketAsync(string name)
    {
        BlobClient bucketBlob = GetContainerClient().GetBlobClient(AzureBlobStorageSemaphoreProvider.GetFencingTokenBucketBlobName(name));
        return long.Parse((await bucketBlob.DownloadContentAsync()).Value.Content.ToString(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<List<string>> ListBlobsAsync(string? prefix)
    {
        var names = new List<string>();
        await foreach (BlobItem blob in GetContainerClient().GetBlobsAsync(BlobTraits.None, BlobStates.None, prefix, CancellationToken.None))
            names.Add(blob.Name);
        return names;
    }
}
