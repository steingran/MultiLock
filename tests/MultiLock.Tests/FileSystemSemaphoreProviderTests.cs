using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiLock.FileSystem;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

public class FileSystemSemaphoreProviderTests : IDisposable
{
    private readonly FileSystemSemaphoreProvider provider;
    private readonly ILoggerFactory loggerFactory;
    private readonly string directoryPath;

    public FileSystemSemaphoreProviderTests()
    {
        loggerFactory = new LoggerFactory();
        directoryPath = Path.Combine(Path.GetTempPath(), $"ml-test-{Guid.NewGuid():N}");
        provider = CreateProvider(directoryPath);
    }

    public void Dispose()
    {
        provider.Dispose();
        loggerFactory.Dispose();
        if (Directory.Exists(directoryPath))
            Directory.Delete(directoryPath, true);
    }

    private FileSystemSemaphoreProvider CreateProvider(string dir) =>
        new(Options.Create(new FileSystemSemaphoreOptions { DirectoryPath = dir }),
            loggerFactory.CreateLogger<FileSystemSemaphoreProvider>());

    private static readonly Dictionary<string, string> NoMeta = [];

    [Fact]
    public async Task TryAcquireAsync_WhenSemaphoreEmpty_ShouldSucceed()
    {
        bool result = await provider.TryAcquireAsync("sem1", "h1", 3, NoMeta, TimeSpan.FromMinutes(5));
        result.ShouldBeTrue();
    }

    [Fact]
    public async Task TryAcquireAsync_WhenSemaphoreFull_ShouldFail()
    {
        await provider.TryAcquireAsync("sem1", "h1", 1, NoMeta, TimeSpan.FromMinutes(5));
        bool result = await provider.TryAcquireAsync("sem1", "h2", 1, NoMeta, TimeSpan.FromMinutes(5));
        result.ShouldBeFalse();
    }

    [Fact]
    public async Task TryAcquireAsync_WhenHolderAlreadyHasSlot_ShouldRenewAndNotDoubleCount()
    {
        await provider.TryAcquireAsync("sem1", "h1", 3, NoMeta, TimeSpan.FromMinutes(5));
        bool result = await provider.TryAcquireAsync("sem1", "h1", 3, NoMeta, TimeSpan.FromMinutes(5));
        result.ShouldBeTrue();
        int count = await provider.GetCurrentCountAsync("sem1", TimeSpan.FromMinutes(5));
        count.ShouldBe(1);
    }

    [Fact]
    public async Task ReleaseAsync_WhenHolding_ShouldRelease()
    {
        await provider.TryAcquireAsync("sem1", "h1", 3, NoMeta, TimeSpan.FromMinutes(5));
        await provider.ReleaseAsync("sem1", "h1");
        bool holding = await provider.IsHoldingAsync("sem1", "h1");
        holding.ShouldBeFalse();
    }

    [Fact]
    public async Task ReleaseAsync_WhenNotHolding_ShouldNotThrow()
    {
        await Should.NotThrowAsync(() => provider.ReleaseAsync("sem1", "h1"));
    }

    [Fact]
    public async Task UpdateHeartbeatAsync_WhenHolding_ShouldReturnTrue()
    {
        await provider.TryAcquireAsync("sem1", "h1", 3, NoMeta, TimeSpan.FromMinutes(5));
        bool result = await provider.UpdateHeartbeatAsync("sem1", "h1", new Dictionary<string, string> { { "k", "v" } });
        result.ShouldBeTrue();
    }

    [Fact]
    public async Task UpdateHeartbeatAsync_WhenNotHolding_ShouldReturnFalse()
    {
        bool result = await provider.UpdateHeartbeatAsync("sem1", "h1", NoMeta);
        result.ShouldBeFalse();
    }

    [Fact]
    public async Task GetCurrentCountAsync_ShouldReturnCorrectCount()
    {
        await provider.TryAcquireAsync("sem1", "h1", 5, NoMeta, TimeSpan.FromMinutes(5));
        await provider.TryAcquireAsync("sem1", "h2", 5, NoMeta, TimeSpan.FromMinutes(5));
        int count = await provider.GetCurrentCountAsync("sem1", TimeSpan.FromMinutes(5));
        count.ShouldBe(2);
    }

    [Fact]
    public async Task GetHoldersAsync_ShouldReturnAllActiveHolders()
    {
        await provider.TryAcquireAsync("sem1", "h1", 5, NoMeta, TimeSpan.FromMinutes(5));
        await provider.TryAcquireAsync("sem1", "h2", 5, NoMeta, TimeSpan.FromMinutes(5));
        IReadOnlyList<SemaphoreHolder> holders = await provider.GetHoldersAsync("sem1");
        holders.Count.ShouldBe(2);
        holders.ShouldContain(h => h.HolderId == "h1");
        holders.ShouldContain(h => h.HolderId == "h2");
    }

    [Fact]
    public async Task IsHoldingAsync_WhenHolding_ShouldReturnTrue()
    {
        await provider.TryAcquireAsync("sem1", "h1", 3, NoMeta, TimeSpan.FromMinutes(5));
        bool holding = await provider.IsHoldingAsync("sem1", "h1");
        holding.ShouldBeTrue();
    }

    [Fact]
    public async Task IsHoldingAsync_WhenNotHolding_ShouldReturnFalse()
    {
        bool holding = await provider.IsHoldingAsync("sem1", "h1");
        holding.ShouldBeFalse();
    }

    [Fact]
    public async Task HealthCheckAsync_ShouldReturnTrue()
    {
        bool healthy = await provider.HealthCheckAsync();
        healthy.ShouldBeTrue();
    }

    [Fact]
    public void Dispose_ShouldNotThrow()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"ml-d-{Guid.NewGuid():N}");
        var p = CreateProvider(tempDir);
        try
        {
            Should.NotThrow(() => p.Dispose());
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task MethodsAfterDispose_ShouldThrowObjectDisposedException()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"ml-d-{Guid.NewGuid():N}");
        var p = CreateProvider(tempDir);
        try
        {
            p.Dispose();

            await Assert.ThrowsAsync<ObjectDisposedException>(
                () => p.TryAcquireAsync("s", "h", 1, NoMeta, TimeSpan.FromMinutes(1)));
            await Assert.ThrowsAsync<ObjectDisposedException>(
                () => p.ReleaseAsync("s", "h"));
            await Assert.ThrowsAsync<ObjectDisposedException>(
                () => p.UpdateHeartbeatAsync("s", "h", NoMeta));
            await Assert.ThrowsAsync<ObjectDisposedException>(
                () => p.GetCurrentCountAsync("s", TimeSpan.FromMinutes(1)));
            await Assert.ThrowsAsync<ObjectDisposedException>(
                () => p.GetHoldersAsync("s"));
            await Assert.ThrowsAsync<ObjectDisposedException>(
                () => p.IsHoldingAsync("s", "h"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task TryAcquireAsync_WithInvalidSemaphoreName_ShouldThrow()
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => provider.TryAcquireAsync("invalid name!", "h1", 1, NoMeta, TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public async Task TryAcquireAsync_WithNullHolderId_ShouldThrow()
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => provider.TryAcquireAsync("sem1", null!, 1, NoMeta, TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public async Task TryAcquireAsync_WithZeroMaxCount_ShouldThrow()
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => provider.TryAcquireAsync("sem1", "h1", 0, NoMeta, TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public async Task TryAcquireAsync_WithZeroSlotTimeout_ShouldThrow()
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => provider.TryAcquireAsync("sem1", "h1", 1, NoMeta, TimeSpan.Zero));
    }

    [Fact]
    public async Task TryAcquireAsync_WithCorruptHolderFile_DoesNotConsumeCapacityAndCleansItUp()
    {
        const string sem = "sem1";
        const string ext = ".holder";

        // Plant a corrupt holder file directly in the semaphore directory, simulating a file left
        // behind by a crash mid-write (the pre-fix failure mode that could under-count live holders
        // and let the count exceed maxCount).
        string semDir = Path.Combine(directoryPath, sem);
        Directory.CreateDirectory(semDir);
        string corruptFile = Path.Combine(semDir, $"corrupt{ext}");
        await File.WriteAllTextAsync(corruptFile, "{ this is not valid json");

        // A corrupt/unreadable file must never be counted as an active holder.
        int countBefore = await provider.GetCurrentCountAsync(sem, TimeSpan.FromMinutes(5));
        countBefore.ShouldBe(0);

        // Fill the semaphore to capacity. The corrupt file must not have consumed a slot...
        (await provider.TryAcquireAsync(sem, "h1", 2, NoMeta, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        (await provider.TryAcquireAsync(sem, "h2", 2, NoMeta, TimeSpan.FromMinutes(5))).ShouldBeTrue();

        // ...and must not let the live count exceed maxCount.
        (await provider.TryAcquireAsync(sem, "h3", 2, NoMeta, TimeSpan.FromMinutes(5))).ShouldBeFalse();

        int count = await provider.GetCurrentCountAsync(sem, TimeSpan.FromMinutes(5));
        count.ShouldBe(2);

        // Cleanup (run on each acquire) should have removed the corrupt file so it cannot accumulate.
        File.Exists(corruptFile).ShouldBeFalse();
    }

    [Fact]
    public async Task TryAcquireAsync_WritesAtomically_LeavesNoTempFilesBehind()
    {
        const string sem = "sem1";
        const string ext = ".holder";

        await provider.TryAcquireAsync(sem, "h1", 3, NoMeta, TimeSpan.FromMinutes(5));
        await provider.UpdateHeartbeatAsync(sem, "h1", new Dictionary<string, string> { { "k", "v" } });

        string semDir = Path.Combine(directoryPath, sem);

        // Atomic writes go through a uniquely named ".tmp-*" file that is moved into place; none must
        // remain after the operation completes, and exactly one valid holder file should exist.
        Directory.GetFiles(semDir, "*.tmp-*").ShouldBeEmpty();
        Directory.GetFiles(semDir, $"*{ext}").Length.ShouldBe(1);
    }

    // Tests for the removal of name directories (issue #235).

    private string StripeDirectory => Path.Combine(directoryPath, FileSystemSemaphoreProvider.StripeDirectoryName);

    private string StripeCounterPath(string semaphoreName) => Path.Combine(
        StripeDirectory,
        $"{FileSystemSemaphoreProvider.GetStripe(Path.Combine(directoryPath, semaphoreName)):D3}.fencing-token");

    private string[] EntriesInBaseDirectory() =>
        Directory.GetFileSystemEntries(directoryPath).Select(Path.GetFileName).ToArray()!;

    private void WriteLegacyDirectory(string semaphoreName, string counter)
    {
        string semDir = Path.Combine(directoryPath, semaphoreName);
        Directory.CreateDirectory(semDir);
        File.WriteAllText(Path.Combine(semDir, FileSystemSemaphoreProvider.LockFileName), "");
        File.WriteAllText(Path.Combine(semDir, FileSystemSemaphoreProvider.FencingTokenFileName), counter);
    }

    [Fact]
    public async Task ReleaseAsync_OfLastHolder_RemovesNameDirectory()
    {
        string semDir = Path.Combine(directoryPath, "sem1");
        await provider.TryAcquireAsync("sem1", "h1", 2, NoMeta, TimeSpan.FromMinutes(5));
        await provider.TryAcquireAsync("sem1", "h2", 2, NoMeta, TimeSpan.FromMinutes(5));

        await provider.ReleaseAsync("sem1", "h1");
        Directory.Exists(semDir).ShouldBeTrue("a holder is left");

        await provider.ReleaseAsync("sem1", "h2");
        Directory.Exists(semDir).ShouldBeFalse();
        EntriesInBaseDirectory().ShouldBe([FileSystemSemaphoreProvider.StripeDirectoryName]);
    }

    [Fact]
    public async Task ManyNames_AfterRelease_LeaveOnlyTheStripeFiles()
    {
        const int names = 600;
        long lastToken = 0;
        for (int i = 0; i < names; i++)
        {
            SemaphoreAcquireResult result = await provider.TryAcquireWithFencingTokenAsync($"order-{i}", "h1", 1, NoMeta, TimeSpan.FromMinutes(5));
            result.FencingToken.ShouldNotBeNull();
            await provider.ReleaseAsync($"order-{i}", "h1");
            lastToken = Math.Max(lastToken, result.FencingToken.Value);
        }

        // The growth is bounded: one lock file and one counter file for each stripe that was used.
        EntriesInBaseDirectory().ShouldBe([FileSystemSemaphoreProvider.StripeDirectoryName]);
        Directory.GetFiles(StripeDirectory).Length.ShouldBeLessThanOrEqualTo(2 * FileSystemSemaphoreProvider.StripeCount);

        // A name that is used again gets a larger token than before.
        SemaphoreAcquireResult first = await provider.TryAcquireWithFencingTokenAsync("order-7", "h1", 1, NoMeta, TimeSpan.FromMinutes(5));
        await provider.ReleaseAsync("order-7", "h1");
        SemaphoreAcquireResult again = await provider.TryAcquireWithFencingTokenAsync("order-7", "h2", 1, NoMeta, TimeSpan.FromMinutes(5));
        again.FencingToken!.Value.ShouldBeGreaterThan(first.FencingToken!.Value);
    }

    [Fact]
    public void GetStripe_ShouldIgnoreCaseAndBeStable()
    {
        FileSystemSemaphoreProvider.GetStripe(Path.Combine(directoryPath, "Order-1"))
            .ShouldBe(FileSystemSemaphoreProvider.GetStripe(Path.Combine(directoryPath, "order-1")));

        // The stripe is part of the file format: it must not change between versions or processes.
        FileSystemSemaphoreProvider.GetStripe(Path.Combine(directoryPath, "sem1")).ShouldBe(GetFnvStripe("SEM1"));
        Enumerable.Range(0, 1000).Select(i => FileSystemSemaphoreProvider.GetStripe($"name-{i}"))
            .ShouldAllBe(stripe => stripe >= 0 && stripe < FileSystemSemaphoreProvider.StripeCount);
    }

    private static int GetFnvStripe(string key)
    {
        uint hash = 2166136261;
        foreach (char c in key)
            hash = (hash ^ c) * 16777619;
        return (int)(hash % FileSystemSemaphoreProvider.StripeCount);
    }

    [Fact]
    public async Task ConcurrentAcquireAndRelease_OnOneName_FromSeveralProviders_ShouldKeepExclusionAndIncreasingTokens()
    {
        const string sem = "busy";
        const int workers = 4;
        const int rounds = 15;
        FileSystemSemaphoreProvider[] providers = Enumerable.Range(0, workers).Select(_ => CreateProvider(directoryPath)).ToArray();
        var tokens = new List<long>();
        int inside = 0;
        int maxInside = 0;

        try
        {
            await Task.WhenAll(Enumerable.Range(0, workers).Select(w => Task.Run(async () =>
            {
                FileSystemSemaphoreProvider p = providers[w];
                for (int round = 0; round < rounds; round++)
                {
                    string holder = $"w{w}-r{round}";
                    SemaphoreAcquireResult result;
                    while (!(result = await p.TryAcquireWithFencingTokenAsync(sem, holder, 1, NoMeta, TimeSpan.FromMinutes(5))).Acquired)
                        await Task.Yield();

                    int now = Interlocked.Increment(ref inside);
                    InterlockedMax(ref maxInside, now);
                    lock (tokens)
                        tokens.Add(result.FencingToken!.Value);

                    // The holder must not be lost while it holds the slot.
                    (await p.UpdateHeartbeatAsync(sem, holder, NoMeta)).ShouldBeTrue();
                    (await p.IsHoldingAsync(sem, holder)).ShouldBeTrue();

                    Interlocked.Decrement(ref inside);
                    await p.ReleaseAsync(sem, holder);
                }
            })));
        }
        finally
        {
            foreach (FileSystemSemaphoreProvider p in providers)
                p.Dispose();
        }

        maxInside.ShouldBe(1);
        tokens.Count.ShouldBe(workers * rounds);
        // With MaxCount = 1 the acquisitions are in order, so the tokens are in increasing order.
        tokens.ShouldBe(tokens.Order().Distinct().ToList());
        Directory.Exists(Path.Combine(directoryPath, sem)).ShouldBeFalse();
        EntriesInBaseDirectory().ShouldBe([FileSystemSemaphoreProvider.StripeDirectoryName]);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref target))
            && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    [Fact]
    public async Task ConcurrentAcquireAndRelease_WithLongHolder_ShouldNeverLoseTheLongHolder()
    {
        const string sem = "shared";
        const int workers = 4;
        const int rounds = 15;
        FileSystemSemaphoreProvider[] providers = Enumerable.Range(0, workers).Select(_ => CreateProvider(directoryPath)).ToArray();
        var tokens = new System.Collections.Concurrent.ConcurrentBag<long>();

        try
        {
            SemaphoreAcquireResult anchor = await provider.TryAcquireWithFencingTokenAsync(sem, "anchor", 10, NoMeta, TimeSpan.FromMinutes(5));
            tokens.Add(anchor.FencingToken!.Value);

            await Task.WhenAll(Enumerable.Range(0, workers).Select(w => Task.Run(async () =>
            {
                FileSystemSemaphoreProvider p = providers[w];
                for (int round = 0; round < rounds; round++)
                {
                    string holder = $"w{w}-r{round}";
                    SemaphoreAcquireResult result = await p.TryAcquireWithFencingTokenAsync(sem, holder, 10, NoMeta, TimeSpan.FromMinutes(5));
                    result.Acquired.ShouldBeTrue();
                    tokens.Add(result.FencingToken!.Value);
                    await p.ReleaseAsync(sem, holder);
                }
            })));

            (await provider.UpdateHeartbeatAsync(sem, "anchor", NoMeta)).ShouldBeTrue();
            (await provider.GetHoldersAsync(sem)).ShouldHaveSingleItem().FencingToken.ShouldBe(anchor.FencingToken);
            tokens.Distinct().Count().ShouldBe(workers * rounds + 1);

            await provider.ReleaseAsync(sem, "anchor");
            Directory.Exists(Path.Combine(directoryPath, sem)).ShouldBeFalse();
        }
        finally
        {
            foreach (FileSystemSemaphoreProvider p in providers)
                p.Dispose();
        }
    }

    [Fact]
    public async Task Upgrade_LegacyCounterInNameDirectory_NextTokenIsLargerAndOldFilesGo()
    {
        WriteLegacyDirectory("sem1", "41");

        SemaphoreAcquireResult first = await provider.TryAcquireWithFencingTokenAsync("sem1", "h1", 1, NoMeta, TimeSpan.FromMinutes(5));
        first.ShouldBe(SemaphoreAcquireResult.Success(42));
        File.Exists(Path.Combine(directoryPath, "sem1", FileSystemSemaphoreProvider.FencingTokenFileName)).ShouldBeFalse();

        await provider.ReleaseAsync("sem1", "h1");
        Directory.Exists(Path.Combine(directoryPath, "sem1")).ShouldBeFalse("the old lock file goes with the directory");

        SemaphoreAcquireResult second = await provider.TryAcquireWithFencingTokenAsync("sem1", "h2", 1, NoMeta, TimeSpan.FromMinutes(5));
        second.ShouldBe(SemaphoreAcquireResult.Success(43));
    }

    [Fact]
    public async Task Upgrade_LegacyCounterLowerThanStripeCounter_NextTokenIsLargerThanBoth()
    {
        // Another name of the same stripe raised the stripe counter above the old counter.
        File.WriteAllText(StripeCounterPathAfterCreate("sem1"), "100");
        WriteLegacyDirectory("sem1", "41");

        SemaphoreAcquireResult result = await provider.TryAcquireWithFencingTokenAsync("sem1", "h1", 1, NoMeta, TimeSpan.FromMinutes(5));

        result.ShouldBe(SemaphoreAcquireResult.Success(101));
    }

    private string StripeCounterPathAfterCreate(string semaphoreName)
    {
        Directory.CreateDirectory(StripeDirectory);
        return StripeCounterPath(semaphoreName);
    }

    [Fact]
    public async Task Upgrade_LegacyDirectoryWithoutHolders_CleanupKeepsTheCounterValue()
    {
        WriteLegacyDirectory("sem1", "41");

        await provider.CleanUpExpiredNamesAsync();

        Directory.Exists(Path.Combine(directoryPath, "sem1")).ShouldBeFalse();
        File.ReadAllText(StripeCounterPath("sem1")).ShouldBe("41");
        (await provider.TryAcquireWithFencingTokenAsync("sem1", "h1", 1, NoMeta, TimeSpan.FromMinutes(5)))
            .ShouldBe(SemaphoreAcquireResult.Success(42));
    }

    [Fact]
    public async Task Upgrade_LegacyCounterNotReadable_DirectoryStays()
    {
        WriteLegacyDirectory("sem1", "not a number");

        await provider.CleanUpExpiredNamesAsync();
        await provider.ReleaseAsync("sem1", "h1");

        // The old value is not known, so the directory and the counter must stay.
        File.ReadAllText(Path.Combine(directoryPath, "sem1", FileSystemSemaphoreProvider.FencingTokenFileName)).ShouldBe("not a number");
    }

    [Fact]
    public async Task StripeCounterNotReadable_AcquiresWithoutTokenAndKeepsDirectoryOfLegacyName()
    {
        File.WriteAllText(StripeCounterPathAfterCreate("sem1"), "broken");
        WriteLegacyDirectory("sem1", "41");

        SemaphoreAcquireResult result = await provider.TryAcquireWithFencingTokenAsync("sem1", "h1", 1, NoMeta, TimeSpan.FromMinutes(5));
        await provider.ReleaseAsync("sem1", "h1");

        result.ShouldBe(SemaphoreAcquireResult.Success(null));
        File.ReadAllText(Path.Combine(directoryPath, "sem1", FileSystemSemaphoreProvider.FencingTokenFileName)).ShouldBe("41");
        File.ReadAllText(StripeCounterPath("sem1")).ShouldBe("broken");
    }

    [Fact]
    public async Task CleanUpExpiredNamesAsync_RemovesNamesWhoseHoldersAllExpired()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        using var p = new FileSystemSemaphoreProvider(
            Options.Create(new FileSystemSemaphoreOptions { DirectoryPath = directoryPath }),
            loggerFactory.CreateLogger<FileSystemSemaphoreProvider>(),
            clock);

        await p.TryAcquireAsync("expired", "h1", 2, NoMeta, TimeSpan.FromMinutes(1));
        await p.TryAcquireAsync("expired", "h2", 2, NoMeta, TimeSpan.FromMinutes(1));
        await p.TryAcquireAsync("long", "h1", 1, NoMeta, TimeSpan.FromMinutes(10));
        await p.TryAcquireAsync("heartbeat", "h1", 1, NoMeta, TimeSpan.FromMinutes(1));

        // A holder file of an earlier version has no slot timeout.
        string legacyDir = Path.Combine(directoryPath, "legacy");
        Directory.CreateDirectory(legacyDir);
        File.WriteAllText(Path.Combine(legacyDir, "old.holder"),
            System.Text.Json.JsonSerializer.Serialize(new { HolderId = "old", AcquiredAt = clock.GetUtcNow(), LastHeartbeat = clock.GetUtcNow(), Metadata = NoMeta }));

        // An empty directory that an acquisition left when it failed.
        Directory.CreateDirectory(Path.Combine(directoryPath, "empty"));

        clock.Advance(TimeSpan.FromSeconds(50));
        (await p.UpdateHeartbeatAsync("heartbeat", "h1", NoMeta)).ShouldBeTrue();
        clock.Advance(TimeSpan.FromSeconds(20));

        await p.CleanUpExpiredNamesAsync();

        EntriesInBaseDirectory().Order().ShouldBe(
            new[] { "heartbeat", "legacy", "long", FileSystemSemaphoreProvider.StripeDirectoryName }.Order());
    }

    [Fact]
    public async Task TryAcquireAsync_AfterCleanupInterval_RemovesExpiredNames()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        using var p = new FileSystemSemaphoreProvider(
            Options.Create(new FileSystemSemaphoreOptions { DirectoryPath = directoryPath }),
            loggerFactory.CreateLogger<FileSystemSemaphoreProvider>(),
            clock);

        await p.TryAcquireAsync("crashed", "h1", 1, NoMeta, TimeSpan.FromMinutes(1));
        clock.Advance(TimeSpan.FromMinutes(2));

        // Before the interval has passed, the cleanup does not run.
        await p.TryAcquireAsync("other", "h1", 1, NoMeta, TimeSpan.FromMinutes(1));
        Directory.Exists(Path.Combine(directoryPath, "crashed")).ShouldBeTrue();

        clock.Advance(p.ExpiredNameCleanupInterval);
        await p.TryAcquireAsync("other", "h1", 1, NoMeta, TimeSpan.FromMinutes(1));

        Directory.Exists(Path.Combine(directoryPath, "crashed")).ShouldBeFalse();
        (await p.IsHoldingAsync("other", "h1")).ShouldBeTrue();
    }

    [Fact]
    public async Task ReleaseAsync_WhenDirectoryDeleteFails_KeepsDirectoryAndRemovesItLater()
    {
        int attempts = 0;
        provider.DeleteDirectory = _ =>
        {
            attempts++;
            throw new IOException("The directory is in use.");
        };
        await provider.TryAcquireAsync("sem1", "h1", 1, NoMeta, TimeSpan.FromMinutes(5));

        await Should.NotThrowAsync(() => provider.ReleaseAsync("sem1", "h1"));

        attempts.ShouldBeGreaterThan(1, "the delete is tried again");
        Directory.Exists(Path.Combine(directoryPath, "sem1")).ShouldBeTrue();
        (await provider.IsHoldingAsync("sem1", "h1")).ShouldBeFalse();

        provider.DeleteDirectory = path => Directory.Delete(path, recursive: false);
        await provider.CleanUpExpiredNamesAsync();
        Directory.Exists(Path.Combine(directoryPath, "sem1")).ShouldBeFalse();
    }

    [Fact]
    public async Task ReleaseAsync_WhenDirectoryDeleteFailsOnce_RemovesDirectory()
    {
        bool failed = false;
        provider.DeleteDirectory = path =>
        {
            if (!failed)
            {
                failed = true;
                throw new UnauthorizedAccessException("Access is denied.");
            }
            Directory.Delete(path, recursive: false);
        };
        await provider.TryAcquireAsync("sem1", "h1", 1, NoMeta, TimeSpan.FromMinutes(5));

        await provider.ReleaseAsync("sem1", "h1");

        failed.ShouldBeTrue();
        Directory.Exists(Path.Combine(directoryPath, "sem1")).ShouldBeFalse();
    }

    [Fact]
    public async Task ReleaseAsync_WithUnknownFileInDirectory_KeepsDirectoryAndFile()
    {
        await provider.TryAcquireAsync("sem1", "h1", 1, NoMeta, TimeSpan.FromMinutes(5));
        string unknownFile = Path.Combine(directoryPath, "sem1", "notes.txt");
        File.WriteAllText(unknownFile, "keep me");
        string staleTemp = Path.Combine(directoryPath, "sem1", "h9.holder.tmp-0123");
        File.WriteAllText(staleTemp, "{");

        await Should.NotThrowAsync(() => provider.ReleaseAsync("sem1", "h1"));

        File.ReadAllText(unknownFile).ShouldBe("keep me");
        File.Exists(staleTemp).ShouldBeFalse("a temporary file from a stopped write is removed");
    }

    [Fact]
    public async Task TryAcquireAsync_WhenFirstHolderWriteFails_TriesAgain()
    {
        int failures = 0;
        provider.WriteFile = (path, content) =>
        {
            if (path.EndsWith(".holder", StringComparison.Ordinal) && failures == 0)
            {
                failures++;
                throw new UnauthorizedAccessException("Access is denied.");
            }
            File.WriteAllText(path, content);
        };

        SemaphoreAcquireResult result = await provider.TryAcquireWithFencingTokenAsync("sem1", "h1", 1, NoMeta, TimeSpan.FromMinutes(5));

        failures.ShouldBe(1);
        result.ShouldBe(SemaphoreAcquireResult.Success(1));
        (await provider.IsHoldingAsync("sem1", "h1")).ShouldBeTrue();
    }

    [Fact]
    public async Task ReadOperations_ForRemovedName_ReturnNothing()
    {
        await provider.TryAcquireAsync("sem1", "h1", 1, NoMeta, TimeSpan.FromMinutes(5));
        await provider.ReleaseAsync("sem1", "h1");

        (await provider.GetCurrentCountAsync("sem1", TimeSpan.FromMinutes(5))).ShouldBe(0);
        (await provider.GetHoldersAsync("sem1")).ShouldBeEmpty();
        (await provider.IsHoldingAsync("sem1", "h1")).ShouldBeFalse();
        (await provider.UpdateHeartbeatAsync("sem1", "h1", NoMeta)).ShouldBeFalse();
    }

    [Fact]
    public async Task CleanUpExpiredNamesAsync_WhenBaseDirectoryIsMissing_DoesNothing()
    {
        string missing = Path.Combine(Path.GetTempPath(), $"ml-missing-{Guid.NewGuid():N}");
        using FileSystemSemaphoreProvider p = CreateProvider(missing);

        await Should.NotThrowAsync(() => p.CleanUpExpiredNamesAsync());
    }

    [Fact]
    public async Task TryAcquireAsync_CleanupThatStopsOnBudget_IsContinuedByTheNextAcquisitions()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        using var p = new FileSystemSemaphoreProvider(
            Options.Create(new FileSystemSemaphoreOptions { DirectoryPath = directoryPath }),
            loggerFactory.CreateLogger<FileSystemSemaphoreProvider>(),
            clock);

        // With no budget, each cleanup processes one directory.
        p.ExpiredNameCleanupBudget = TimeSpan.Zero;
        WriteLegacyDirectory("a1", "1");
        WriteLegacyDirectory("a2", "2");
        WriteLegacyDirectory("a3", "3");
        await p.TryAcquireAsync("x", "h1", 1, NoMeta, TimeSpan.FromMinutes(10));
        clock.Advance(p.ExpiredNameCleanupInterval);

        string[] Left() => EntriesInBaseDirectory().Where(e => e.StartsWith('a')).Order().ToArray();

        await p.TryAcquireAsync("x", "h1", 1, NoMeta, TimeSpan.FromMinutes(10));
        Left().ShouldBe(["a2", "a3"]);
        await p.TryAcquireAsync("x", "h1", 1, NoMeta, TimeSpan.FromMinutes(10));
        Left().ShouldBe(["a3"]);
        await p.TryAcquireAsync("x", "h1", 1, NoMeta, TimeSpan.FromMinutes(10));
        Left().ShouldBeEmpty();

        // The next call processes "x" (in use, it stays) and completes the cleanup; the one after
        // it does not start a cleanup, because the interval has not passed again.
        await p.TryAcquireAsync("x", "h1", 1, NoMeta, TimeSpan.FromMinutes(10));
        WriteLegacyDirectory("b1", "1");
        await p.TryAcquireAsync("x", "h1", 1, NoMeta, TimeSpan.FromMinutes(10));
        Directory.Exists(Path.Combine(directoryPath, "b1")).ShouldBeTrue();
        Directory.Exists(Path.Combine(directoryPath, "x")).ShouldBeTrue();

        // The counters of the removed names were kept: a3 had 3.
        (await p.TryAcquireWithFencingTokenAsync("a3", "h1", 1, NoMeta, TimeSpan.FromMinutes(10))).FencingToken!.Value.ShouldBeGreaterThan(3);
    }
}
