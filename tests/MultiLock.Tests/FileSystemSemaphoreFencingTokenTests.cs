using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiLock.FileSystem;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

/// <summary>
/// Tests for the fencing token counter file of the File System semaphore provider.
/// </summary>
public class FileSystemSemaphoreFencingTokenTests : IDisposable
{
    private const string semaphoreName = "sem1";
    private static readonly Dictionary<string, string> noMetadata = [];
    private static readonly TimeSpan slotTimeout = TimeSpan.FromMinutes(5);

    private readonly ILoggerFactory loggerFactory = new LoggerFactory();
    private readonly string directoryPath = Path.Combine(Path.GetTempPath(), $"ml-fencing-{Guid.NewGuid():N}");
    private readonly List<FileSystemSemaphoreProvider> providers = [];

    public void Dispose()
    {
        foreach (FileSystemSemaphoreProvider provider in providers)
            provider.Dispose();
        loggerFactory.Dispose();
        if (Directory.Exists(directoryPath))
            Directory.Delete(directoryPath, true);
    }

    private string SemaphoreDirectory => Path.Combine(directoryPath, semaphoreName);

    // The counter file of earlier versions, in the directory of the name.
    private string CounterFilePath => Path.Combine(SemaphoreDirectory, FileSystemSemaphoreProvider.FencingTokenFileName);

    private string StripeCounterFilePath => Path.Combine(
        directoryPath,
        FileSystemSemaphoreProvider.StripeDirectoryName,
        $"{FileSystemSemaphoreProvider.GetStripe(SemaphoreDirectory):D3}.fencing-token");

    private FileSystemSemaphoreProvider CreateProvider(string fileExtension = ".holder")
    {
        var provider = new FileSystemSemaphoreProvider(
            Options.Create(new FileSystemSemaphoreOptions { DirectoryPath = directoryPath, FileExtension = fileExtension }),
            loggerFactory.CreateLogger<FileSystemSemaphoreProvider>());
        providers.Add(provider);
        return provider;
    }

    [Fact]
    public async Task TryAcquireWithFencingTokenAsync_AcrossReleaseAndProviderInstances_ShouldIncrease()
    {
        FileSystemSemaphoreProvider provider1 = CreateProvider();
        FileSystemSemaphoreProvider provider2 = CreateProvider();

        SemaphoreAcquireResult first = await provider1.TryAcquireWithFencingTokenAsync(semaphoreName, "h1", 1, noMetadata, slotTimeout);
        SemaphoreAcquireResult refused = await provider2.TryAcquireWithFencingTokenAsync(semaphoreName, "h2", 1, noMetadata, slotTimeout);
        await provider1.ReleaseAsync(semaphoreName, "h1");
        SemaphoreAcquireResult second = await provider2.TryAcquireWithFencingTokenAsync(semaphoreName, "h2", 1, noMetadata, slotTimeout);
        await provider2.ReleaseAsync(semaphoreName, "h2");
        SemaphoreAcquireResult third = await provider1.TryAcquireWithFencingTokenAsync(semaphoreName, "h1", 1, noMetadata, slotTimeout);

        first.ShouldBe(SemaphoreAcquireResult.Success(1));
        refused.ShouldBe(SemaphoreAcquireResult.NotAcquired);
        second.ShouldBe(SemaphoreAcquireResult.Success(2));
        third.ShouldBe(SemaphoreAcquireResult.Success(3));

        // The counter stays in the stripe when the directory of the name is removed.
        await provider1.ReleaseAsync(semaphoreName, "h1");
        Directory.Exists(SemaphoreDirectory).ShouldBeFalse();
        File.ReadAllText(StripeCounterFilePath).ShouldBe("3");
    }

    [Fact]
    public async Task TryAcquireWithFencingTokenAsync_RenewalAndHeartbeat_ShouldKeepToken()
    {
        FileSystemSemaphoreProvider provider = CreateProvider();

        SemaphoreAcquireResult first = await provider.TryAcquireWithFencingTokenAsync(semaphoreName, "h1", 1, noMetadata, slotTimeout);
        (await provider.UpdateHeartbeatAsync(semaphoreName, "h1", noMetadata)).ShouldBeTrue();
        SemaphoreAcquireResult renewal = await provider.TryAcquireWithFencingTokenAsync(semaphoreName, "h1", 1, noMetadata, slotTimeout);
        (await provider.TryAcquireAsync(semaphoreName, "h1", 1, noMetadata, slotTimeout)).ShouldBeTrue();

        first.FencingToken.ShouldNotBeNull();
        renewal.ShouldBe(first);
        IReadOnlyList<SemaphoreHolder> holders = await provider.GetHoldersAsync(semaphoreName);
        holders.ShouldHaveSingleItem().FencingToken.ShouldBe(first.FencingToken);
    }

    [Theory]
    [InlineData(FileSystemSemaphoreProvider.FencingTokenFileName)]
    [InlineData(FileSystemSemaphoreProvider.LockFileName)]
    public async Task CounterAndLockFile_ShouldNotBeCountedOrCleanedUpAsHolder(string fileExtension)
    {
        // With these extensions the counter file or the lock file matches the search pattern for
        // holder files. Such a file must not be counted as a holder, and the cleanup must not
        // delete it as a corrupt file.
        FileSystemSemaphoreProvider provider = CreateProvider(fileExtension);

        SemaphoreAcquireResult first = await provider.TryAcquireWithFencingTokenAsync(semaphoreName, "h1", 1, noMetadata, slotTimeout);
        (await provider.GetCurrentCountAsync(semaphoreName, slotTimeout)).ShouldBe(1);
        (await provider.GetHoldersAsync(semaphoreName)).Count.ShouldBe(1);

        await provider.ReleaseAsync(semaphoreName, "h1");
        (await provider.GetCurrentCountAsync(semaphoreName, slotTimeout)).ShouldBe(0);

        // This call runs the cleanup before it acquires.
        SemaphoreAcquireResult second = await provider.TryAcquireWithFencingTokenAsync(semaphoreName, "h2", 1, noMetadata, slotTimeout);

        first.ShouldBe(SemaphoreAcquireResult.Success(1));
        second.ShouldBe(SemaphoreAcquireResult.Success(2));
        File.ReadAllText(StripeCounterFilePath).ShouldBe("2");
    }

    [Fact]
    public async Task TryAcquireWithFencingTokenAsync_HolderFileFromEarlierVersion_ShouldHaveNoTokenUntilAcquiredAgain()
    {
        // Arrange: a directory as version 2.1.0 left it: a holder file without a token, and no
        // counter file.
        Directory.CreateDirectory(SemaphoreDirectory);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string oldJson = JsonSerializer.Serialize(new
        {
            HolderId = "old-holder",
            AcquiredAt = now,
            LastHeartbeat = now,
            Metadata = new Dictionary<string, string>()
        });
        File.WriteAllText(Path.Combine(SemaphoreDirectory, "old-holder.holder"), oldJson);
        FileSystemSemaphoreProvider provider = CreateProvider();

        // Act
        SemaphoreAcquireResult renewal = await provider.TryAcquireWithFencingTokenAsync(semaphoreName, "old-holder", 2, noMetadata, slotTimeout);
        SemaphoreAcquireResult newHolder = await provider.TryAcquireWithFencingTokenAsync(semaphoreName, "new-holder", 2, noMetadata, slotTimeout);
        IReadOnlyList<SemaphoreHolder> holders = await provider.GetHoldersAsync(semaphoreName);
        await provider.ReleaseAsync(semaphoreName, "old-holder");
        SemaphoreAcquireResult oldHolderAgain = await provider.TryAcquireWithFencingTokenAsync(semaphoreName, "old-holder", 2, noMetadata, slotTimeout);

        // Assert: the old slot is renewed without an invented token. New acquisitions get tokens.
        renewal.ShouldBe(SemaphoreAcquireResult.Success(null));
        newHolder.ShouldBe(SemaphoreAcquireResult.Success(1));
        holders.Single(h => h.HolderId == "old-holder").FencingToken.ShouldBeNull();
        holders.Single(h => h.HolderId == "new-holder").FencingToken.ShouldBe(1);
        oldHolderAgain.ShouldBe(SemaphoreAcquireResult.Success(2));
    }

    [Theory]
    [InlineData("not a number")]
    [InlineData("")]
    [InlineData("-5")]
    [InlineData("9223372036854775807")]
    public async Task TryAcquireWithFencingTokenAsync_WhenCounterFileIsNotUsable_ShouldAcquireWithoutToken(string content)
    {
        Directory.CreateDirectory(SemaphoreDirectory);
        File.WriteAllText(CounterFilePath, content);
        FileSystemSemaphoreProvider provider = CreateProvider();

        SemaphoreAcquireResult result = await provider.TryAcquireWithFencingTokenAsync(semaphoreName, "h1", 1, noMetadata, slotTimeout);

        // The semaphore continues to work, no token is invented, and the file is not replaced.
        result.ShouldBe(SemaphoreAcquireResult.Success(null));
        (await provider.IsHoldingAsync(semaphoreName, "h1")).ShouldBeTrue();
        (await provider.GetHoldersAsync(semaphoreName)).ShouldHaveSingleItem().FencingToken.ShouldBeNull();
        File.ReadAllText(CounterFilePath).ShouldBe(content);
    }

    [Fact]
    public async Task TryAcquireWithFencingTokenAsync_ConcurrentAcquirers_ShouldGetDistinctTokens()
    {
        const int holders = 20;
        FileSystemSemaphoreProvider provider1 = CreateProvider();
        FileSystemSemaphoreProvider provider2 = CreateProvider();

        SemaphoreAcquireResult[] results = await Task.WhenAll(Enumerable.Range(0, holders).Select(i => Task.Run(() =>
            (i % 2 == 0 ? provider1 : provider2).TryAcquireWithFencingTokenAsync(
                semaphoreName, $"h{i}", holders, noMetadata, slotTimeout))));

        results.ShouldAllBe(r => r.Acquired && r.FencingToken != null);
        results.Select(r => r.FencingToken!.Value).Order().ShouldBe(Enumerable.Range(1, holders).Select(i => (long)i));
    }
}
