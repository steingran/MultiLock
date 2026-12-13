using MultiLock.AzureBlobStorage;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

/// <summary>
/// The bucket of a semaphore name is part of the storage format of the Azure Blob Storage
/// semaphore provider: if a name moved to another counter blob, its fencing tokens could go back.
/// These tests pin the hash, so that a change to it fails here.
/// </summary>
public class AzureBlobStorageSemaphoreBucketTests
{
    [Theory]
    [InlineData("a", 18)]
    [InlineData("my-semaphore", 196)]
    [InlineData("orders.order.3a123", 86)]
    [InlineData("fencing-semaphore", 206)]
    public void GetFencingTokenBucket_ShouldBeStable(string semaphoreName, int expectedBucket)
    {
        AzureBlobStorageSemaphoreProvider.GetFencingTokenBucket(semaphoreName).ShouldBe(expectedBucket);
    }

    [Fact]
    public void GetFencingTokenBucket_LongName_ShouldBeStable()
    {
        AzureBlobStorageSemaphoreProvider.GetFencingTokenBucket(new string('x', 200)).ShouldBe(62);
    }

    [Fact]
    public void FencingTokenBucketCount_ShouldNotChange()
    {
        AzureBlobStorageSemaphoreProvider.FencingTokenBucketCount.ShouldBe(256);
    }

    [Fact]
    public void GetFencingTokenBucket_ManyNames_ShouldStayInRangeAndUseManyBuckets()
    {
        int[] buckets = Enumerable.Range(0, 10_000)
            .Select(i => AzureBlobStorageSemaphoreProvider.GetFencingTokenBucket($"orders.{i}"))
            .ToArray();

        buckets.ShouldAllBe(b => b >= 0 && b < AzureBlobStorageSemaphoreProvider.FencingTokenBucketCount);
        buckets.Distinct().Count().ShouldBe(AzureBlobStorageSemaphoreProvider.FencingTokenBucketCount);
    }

    [Fact]
    public void GetFencingTokenBucketBlobName_ShouldHaveThreeDigitsAndASlash()
    {
        AzureBlobStorageSemaphoreProvider.GetFencingTokenBucketBlobName("a").ShouldBe("fencing-token-buckets/018");
        AzureBlobStorageSemaphoreProvider.GetFencingTokenBucketBlobName("my-semaphore").ShouldBe("fencing-token-buckets/196");
    }

    [Fact]
    public void GetOldFencingTokenBlobName_ShouldBeTheNameOfEarlierVersions()
    {
        AzureBlobStorageSemaphoreProvider.GetOldFencingTokenBlobName("my-semaphore").ShouldBe("my-semaphore.fencing-token");
    }

    [Theory]
    [InlineData("name/with/slash")]
    [InlineData("fencing-token-buckets/018")]
    public void SemaphoreNameWithSlash_ShouldBeRefused_SoItCannotCollideWithABucketBlob(string semaphoreName)
    {
        Should.Throw<ArgumentException>(() => ParameterValidation.ValidateSemaphoreName(semaphoreName));
    }
}
