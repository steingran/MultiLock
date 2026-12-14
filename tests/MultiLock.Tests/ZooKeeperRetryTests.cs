using Microsoft.Extensions.Logging.Abstractions;
using MultiLock.ZooKeeper;
using org.apache.zookeeper;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

public class ZooKeeperRetryTests
{
    private const string Parent = "/root/group";
    private const string Prefix = "participant-0123456789abcdef0123456789abcdef-";

    private static ZooKeeperRetry CreateRetry(int maxRetries = 3) =>
        new(maxRetries, TimeSpan.Zero, NullLogger.Instance);

    [Fact]
    public async Task Execute_AfterConnectionLoss_RetriesUntilTheOperationSucceeds()
    {
        int calls = 0;

        int result = await CreateRetry().ExecuteAsync(
            () => ++calls < 3 ? throw new KeeperException.ConnectionLossException() : Task.FromResult(42),
            CancellationToken.None);

        result.ShouldBe(42);
        calls.ShouldBe(3);
    }

    [Fact]
    public async Task Execute_WhenTheConnectionStaysLost_ThrowsAfterMaxRetries()
    {
        int calls = 0;

        await Should.ThrowAsync<KeeperException.ConnectionLossException>(() => CreateRetry(maxRetries: 2).ExecuteAsync(
            () =>
            {
                calls++;
                return Task.FromException(new KeeperException.ConnectionLossException());
            },
            CancellationToken.None));

        calls.ShouldBe(3, "one call and two retries");
    }

    [Fact]
    public async Task Execute_WithZeroMaxRetries_DoesNotRetry()
    {
        int calls = 0;

        await Should.ThrowAsync<KeeperException.ConnectionLossException>(() => CreateRetry(maxRetries: 0).ExecuteAsync(
            () =>
            {
                calls++;
                return Task.FromException(new KeeperException.ConnectionLossException());
            },
            CancellationToken.None));

        calls.ShouldBe(1);
    }

    [Fact]
    public async Task Execute_OnSessionExpiry_DoesNotRetry()
    {
        int calls = 0;

        await Should.ThrowAsync<KeeperException.SessionExpiredException>(() => CreateRetry().ExecuteAsync(
            () =>
            {
                calls++;
                return Task.FromException(new KeeperException.SessionExpiredException());
            },
            CancellationToken.None));

        calls.ShouldBe(1, "a session expiry is not recoverable by a retry");
    }

    [Fact]
    public async Task Execute_WhenCanceledDuringTheWait_ThrowsOperationCanceledException()
    {
        var retry = new ZooKeeperRetry(3, TimeSpan.FromMinutes(1), NullLogger.Instance);
        using var cancellation = new CancellationTokenSource();
        int calls = 0;

        Task operation = retry.ExecuteAsync(
            () =>
            {
                calls++;
                return Task.FromException(new KeeperException.ConnectionLossException());
            },
            cancellation.Token);
        await cancellation.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(operation);
        calls.ShouldBe(1);
    }

    [Fact]
    public async Task CreateSequential_WhenTheLostCreateWasApplied_TakesThatNodeAndDoesNotCreateAgain()
    {
        var created = new List<string>();
        int creates = 0;

        string path = await CreateRetry().CreateSequentialAsync(
            Parent,
            Prefix,
            nodePath =>
            {
                creates++;
                // The server creates the node, but the client loses the connection before the reply.
                created.Add(Prefix + "0000000007");
                nodePath.ShouldBe($"{Parent}/{Prefix}");
                return Task.FromException<string>(new KeeperException.ConnectionLossException());
            },
            parent =>
            {
                parent.ShouldBe(Parent);
                return Task.FromResult(new List<string>(created) { "other-0000000003" });
            });

        path.ShouldBe($"{Parent}/{Prefix}0000000007");
        creates.ShouldBe(1);
    }

    [Fact]
    public async Task CreateSequential_WhenTheLostCreateWasNotApplied_CreatesTheNodeAgain()
    {
        int creates = 0;

        string path = await CreateRetry().CreateSequentialAsync(
            Parent,
            Prefix,
            nodePath => ++creates == 1
                ? Task.FromException<string>(new KeeperException.ConnectionLossException())
                : Task.FromResult(nodePath + "0000000008"),
            _ => Task.FromResult(new List<string> { "other-0000000003" }));

        path.ShouldBe($"{Parent}/{Prefix}0000000008");
        creates.ShouldBe(2);
    }

    [Fact]
    public async Task CreateSequential_WhenTheConnectionIsLostWhileListingChildren_RetriesTheCheck()
    {
        int listings = 0;
        int creates = 0;

        string path = await CreateRetry().CreateSequentialAsync(
            Parent,
            Prefix,
            _ =>
            {
                creates++;
                return Task.FromException<string>(new KeeperException.ConnectionLossException());
            },
            _ => ++listings == 1
                ? Task.FromException<List<string>>(new KeeperException.ConnectionLossException())
                : Task.FromResult(new List<string> { Prefix + "0000000009" }));

        path.ShouldBe($"{Parent}/{Prefix}0000000009");
        creates.ShouldBe(1);
        listings.ShouldBe(2);
    }

    [Fact]
    public async Task CreateSequential_OnTheFirstAttempt_DoesNotListChildren()
    {
        string path = await CreateRetry().CreateSequentialAsync(
            Parent,
            Prefix,
            nodePath => Task.FromResult(nodePath + "0000000001"),
            _ => throw new InvalidOperationException("Unexpected listing"));

        path.ShouldBe($"{Parent}/{Prefix}0000000001");
    }

    [Fact]
    public async Task CreateSequential_WhenTheConnectionStaysLost_ThrowsAfterMaxRetries()
    {
        int creates = 0;

        await Should.ThrowAsync<KeeperException.ConnectionLossException>(() => CreateRetry(maxRetries: 2).CreateSequentialAsync(
            Parent,
            Prefix,
            _ =>
            {
                creates++;
                return Task.FromException<string>(new KeeperException.ConnectionLossException());
            },
            _ => Task.FromResult(new List<string>())));

        creates.ShouldBe(3);
    }

    [Fact]
    public async Task UpdateData_WritesTheNewDataWithTheVersionThatWasRead()
    {
        byte[]? written = null;
        int writtenVersion = -1;

        ZooKeeperDataUpdate result = await CreateRetry().UpdateDataAsync(
            () => Task.FromResult((new byte[] { 1 }, 7)),
            data => [data[0], 2],
            (data, version) =>
            {
                written = data;
                writtenVersion = version;
                return Task.CompletedTask;
            },
            CancellationToken.None);

        result.ShouldBe(ZooKeeperDataUpdate.Updated);
        written.ShouldBe(new byte[] { 1, 2 });
        writtenVersion.ShouldBe(7);
    }

    [Fact]
    public async Task UpdateData_WhenTheUpdateReturnsNull_DoesNotWrite()
    {
        int writes = 0;

        ZooKeeperDataUpdate result = await CreateRetry().UpdateDataAsync(
            () => Task.FromResult((new byte[] { 1 }, 0)),
            _ => null,
            (_, _) =>
            {
                writes++;
                return Task.CompletedTask;
            },
            CancellationToken.None);

        result.ShouldBe(ZooKeeperDataUpdate.Skipped);
        writes.ShouldBe(0);
    }

    [Fact]
    public async Task UpdateData_WhenTheReadFindsNoNode_ReturnsNoNode()
    {
        ZooKeeperDataUpdate result = await CreateRetry().UpdateDataAsync(
            () => Task.FromException<(byte[], int)>(new KeeperException.NoNodeException("/root/group/node")),
            data => data,
            (_, _) => Task.CompletedTask,
            CancellationToken.None);

        result.ShouldBe(ZooKeeperDataUpdate.NoNode);
    }

    [Fact]
    public async Task UpdateData_WhenTheNodeIsDeletedBeforeTheWrite_ReturnsNoNode()
    {
        ZooKeeperDataUpdate result = await CreateRetry().UpdateDataAsync(
            () => Task.FromResult((new byte[] { 1 }, 0)),
            data => data,
            (_, _) => Task.FromException(new KeeperException.NoNodeException("/root/group/node")),
            CancellationToken.None);

        result.ShouldBe(ZooKeeperDataUpdate.NoNode);
    }

    [Fact]
    public async Task UpdateData_AfterAConnectionLossOnTheWrite_ReadsAgainAndWritesWithTheNewVersion()
    {
        // The lost write was applied, so the node has a new version. A retry of only the write would
        // fail on the version.
        int version = 3;
        var writtenVersions = new List<int>();

        ZooKeeperDataUpdate result = await CreateRetry().UpdateDataAsync(
            () => Task.FromResult((new byte[] { 1 }, version)),
            data => data,
            (_, writeVersion) =>
            {
                writtenVersions.Add(writeVersion);
                if (writtenVersions.Count == 1)
                {
                    version++;
                    return Task.FromException(new KeeperException.ConnectionLossException());
                }

                return Task.CompletedTask;
            },
            CancellationToken.None);

        result.ShouldBe(ZooKeeperDataUpdate.Updated);
        writtenVersions.ShouldBe([3, 4]);
    }

    [Fact]
    public async Task UpdateData_AfterAVersionConflict_ReadsAgainAndWritesWithTheNewVersion()
    {
        int reads = 0;
        var writtenVersions = new List<int>();

        ZooKeeperDataUpdate result = await CreateRetry().UpdateDataAsync(
            () => Task.FromResult((new byte[] { 1 }, reads++)),
            data => data,
            (_, version) =>
            {
                writtenVersions.Add(version);
                return version == 0
                    ? Task.FromException(new KeeperException.BadVersionException("/root/group/node"))
                    : Task.CompletedTask;
            },
            CancellationToken.None);

        result.ShouldBe(ZooKeeperDataUpdate.Updated);
        writtenVersions.ShouldBe([0, 1]);
    }

    [Fact]
    public async Task UpdateData_WhenTheVersionKeepsChanging_ThrowsAfterMaxVersionConflicts()
    {
        int writes = 0;

        await Should.ThrowAsync<KeeperException.BadVersionException>(() => CreateRetry().UpdateDataAsync(
            () => Task.FromResult((new byte[] { 1 }, 0)),
            data => data,
            (_, _) =>
            {
                writes++;
                return Task.FromException(new KeeperException.BadVersionException("/root/group/node"));
            },
            CancellationToken.None));

        writes.ShouldBe(ZooKeeperRetry.MaxVersionConflicts + 1);
    }

    [Fact]
    public async Task UpdateData_CountsVersionConflictsOverConnectionLossRetries()
    {
        // A connection loss after some version conflicts does not start a new count of conflicts.
        int writes = 0;

        await Should.ThrowAsync<KeeperException.BadVersionException>(() => CreateRetry().UpdateDataAsync(
            () => Task.FromResult((new byte[] { 1 }, 0)),
            data => data,
            (_, _) =>
            {
                writes++;
                return writes == 3
                    ? Task.FromException(new KeeperException.ConnectionLossException())
                    : Task.FromException(new KeeperException.BadVersionException("/root/group/node"));
            },
            CancellationToken.None));

        writes.ShouldBe(ZooKeeperRetry.MaxVersionConflicts + 2, "the conflicts, the last conflict that is thrown, and one connection loss");
    }

    [Theory]
    [InlineData(1000, 0, 1000)]
    [InlineData(1000, 1, 2000)]
    [InlineData(1000, 2, 4000)]
    [InlineData(1000, 9, 30000)]
    [InlineData(60000, 3, 60000)]
    [InlineData(0, 5, 0)]
    public void GetDelay_DoublesForEachRetry_UpToTheCap(int retryDelayMs, int attempt, int expectedMs)
    {
        var retry = new ZooKeeperRetry(10, TimeSpan.FromMilliseconds(retryDelayMs), NullLogger.Instance);

        retry.GetDelay(attempt).ShouldBe(TimeSpan.FromMilliseconds(expectedMs));
    }
}
