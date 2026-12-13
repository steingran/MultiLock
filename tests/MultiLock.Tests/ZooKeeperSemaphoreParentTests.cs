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
}
