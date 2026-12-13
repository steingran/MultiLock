using Microsoft.Extensions.Logging.Abstractions;
using MultiLock.ZooKeeper;
using org.apache.zookeeper;
using org.apache.zookeeper.data;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

public class ZooKeeperSemaphoreParentTests
{
    [Fact]
    public async Task DeleteParent_UsesObservedVersion_AndToleratesConcurrentChanges()
    {
        const string parent = "/root/name";
        var stat = new Stat(1, 1, 0, 0, 7, 2, 0, 0, 0, 0, 1);
        KeeperException?[] outcomes =
        [
            null,
            new KeeperException.NotEmptyException(parent),
            new KeeperException.NoNodeException(parent),
            new KeeperException.BadVersionException(parent)
        ];

        foreach (var outcome in outcomes)
        {
            int calls = 0;
            await ZooKeeperSemaphoreProvider.TryDeleteParentAsync(parent, stat, (path, version) =>
            {
                calls++;
                path.ShouldBe(parent);
                version.ShouldBe(7);
                return outcome == null ? Task.CompletedTask : Task.FromException(outcome);
            });
            calls.ShouldBe(1);
        }
    }

    [Theory]
    [InlineData(1, 0, 0)]
    [InlineData(0, 1, 0)]
    [InlineData(0, 0, 1)]
    public async Task DeleteParent_SkipsLiveOrUnrelatedNodes(int children, int owner, int dataLength)
    {
        var stat = new Stat(1, 1, 0, 0, 7, 2, 0, owner, dataLength, children, 1);
        await ZooKeeperSemaphoreProvider.TryDeleteParentAsync("/root/name", stat,
            (_, _) => throw new InvalidOperationException("Unexpected delete"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("/root/name/holder-0000000000")]
    public async Task MissingParent_RepeatsAdmissionCheck(string? nextResult)
    {
        int attempts = 0;
        string? result = await ZooKeeperSemaphoreProvider.RetryOnMissingParentAsync(
            () => ++attempts == 1
                ? throw new KeeperException.NoNodeException("/root/name")
                : Task.FromResult(nextResult),
            CancellationToken.None);

        attempts.ShouldBe(2);
        result.ShouldBe(nextResult);
    }

    [Fact]
    public async Task RepeatedParentDeletion_ReturnsWithoutClaimingASlot()
    {
        int attempts = 0;
        string? result = await ZooKeeperSemaphoreProvider.RetryOnMissingParentAsync(() =>
        {
            attempts++;
            if (attempts > 5)
                throw new InvalidOperationException("Retry limit exceeded");
            throw new KeeperException.NoNodeException("/root/name");
        }, CancellationToken.None);

        result.ShouldBeNull();
        attempts.ShouldBe(5);
    }

    [Fact]
    public async Task Cancellation_StopsRetryAfterMissingParent()
    {
        using var cancellation = new CancellationTokenSource();
        await Should.ThrowAsync<OperationCanceledException>(() =>
            ZooKeeperSemaphoreProvider.RetryOnMissingParentAsync(() =>
            {
                cancellation.Cancel();
                throw new KeeperException.NoNodeException("/root/name");
            }, cancellation.Token));
    }

    [Fact]
    public async Task DeleteHolder_WhenHolderIsAlreadyGone_StillCleansUpTheParent()
    {
        string? parent = null;
        await ZooKeeperSemaphoreProvider.DeleteHolderAsync(
            "/root/name/holder-1",
            path => Task.FromException(new KeeperException.NoNodeException(path)),
            path =>
            {
                parent = path;
                return Task.CompletedTask;
            });

        parent.ShouldBe("/root/name");
    }

    [Fact]
    public async Task DeleteEmptyParent_WhenZooKeeperFails_LogsAndDoesNotThrow()
    {
        bool deleted = false;
        await ZooKeeperSemaphoreProvider.DeleteEmptyParentAsync(
            "/root/name",
            path => Task.FromException<Stat?>(new KeeperException.ConnectionLossException()),
            (_, _) =>
            {
                deleted = true;
                return Task.CompletedTask;
            },
            NullLogger.Instance);

        deleted.ShouldBeFalse();
    }

    [Fact]
    public async Task DeleteHolders_StopsAtTheFirstZooKeeperError_AndDoesNotThrow()
    {
        var attempted = new List<string>();
        await ZooKeeperSemaphoreProvider.DeleteHoldersAsync(
            ["/root/a/h-1", "/root/b/h-2", "/root/c/h-3"],
            path =>
            {
                attempted.Add(path);
                return path.Contains("/b/")
                    ? Task.FromException(new KeeperException.ConnectionLossException())
                    : Task.CompletedTask;
            },
            NullLogger.Instance);

        attempted.ShouldBe(["/root/a/h-1", "/root/b/h-2"]);
    }

    [Fact]
    public async Task SweepOnce_DeletesEmptyParentsUnderTheRoot_UntilAskedToStop()
    {
        var cleaned = new List<string>();
        await ZooKeeperSemaphoreProvider.SweepOnceAsync(
            "/root",
            _ => Task.FromResult(new List<string> { "a", "b", "c" }),
            () => cleaned.Count == 2,
            path =>
            {
                cleaned.Add(path);
                return Task.CompletedTask;
            },
            NullLogger.Instance);

        cleaned.ShouldBe(["/root/a", "/root/b"]);
    }

    [Fact]
    public async Task SweepOnce_WhenRootIsMissingOrZooKeeperFails_DoesNotThrow()
    {
        Exception[] failures = [new KeeperException.NoNodeException("/root"), new KeeperException.ConnectionLossException()];
        foreach (Exception failure in failures)
        {
            await ZooKeeperSemaphoreProvider.SweepOnceAsync(
                "/root",
                _ => Task.FromException<List<string>>(failure),
                () => false,
                _ => throw new InvalidOperationException("No parent to clean up."),
                NullLogger.Instance);
        }
    }
}
