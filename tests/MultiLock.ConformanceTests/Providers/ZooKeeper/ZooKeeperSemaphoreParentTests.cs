using Microsoft.Extensions.Options;
using MultiLock.ConformanceTests.Infrastructure;
using MultiLock.ZooKeeper;
using org.apache.zookeeper;
using Shouldly;
using Xunit;
using ZooKeeperClient = org.apache.zookeeper.ZooKeeper;

namespace MultiLock.ConformanceTests.Providers.ZooKeeper;

[Collection(ZooKeeperBackend.Collection)]
public sealed class ZooKeeperSemaphoreParentTests(ZooKeeperBackend backend)
{
    private readonly string root = $"/semaphores-{Guid.NewGuid():N}";
    private static readonly TimeSpan timeout = ZooKeeperBackend.SessionTimeout;
    private static readonly Dictionary<string, string> metadata = new();

    [Fact]
    public async Task LastRelease_RemovesParent_AndReacquireGetsLargerToken()
    {
        await using var first = CreateProvider();
        await using var second = CreateProvider();
        var observer = CreateClient();
        try
        {
            const string name = "order";
            string path = $"{root}/{name}";
            (await first.TryAcquireAsync(name, "a", 2, metadata, timeout)).ShouldBeTrue();
            var before = await second.TryAcquireWithFencingTokenAsync(name, "b", 2, metadata, timeout);
            before.Acquired.ShouldBeTrue();
            await first.ReleaseAsync(name, "a");
            (await observer.getChildrenAsync(path)).Children.Count.ShouldBe(1);
            await second.ReleaseAsync(name, "b");
            (await observer.existsAsync(path)).ShouldBeNull();
            (await observer.getChildrenAsync(root)).Children.ShouldBeEmpty();
            (await first.GetCurrentCountAsync(name, timeout)).ShouldBe(0);
            (await first.GetHoldersAsync(name)).ShouldBeEmpty();

            var after = await first.TryAcquireWithFencingTokenAsync(name, "b", 2, metadata, timeout);
            after.Acquired.ShouldBeTrue();
            (after.FencingToken > before.FencingToken).ShouldBeTrue();
            await first.ReleaseAsync(name, "b");
            (await observer.existsAsync(path)).ShouldBeNull();
        }
        finally
        {
            await observer.closeAsync();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sweep_RemovesLegacyParentAfterServerDeletesEphemeralHolder(bool alreadyRunning)
    {
        var observer = CreateClient();
        try
        {
            string path = $"{root}/abandoned";
            await observer.createAsync(root, [], ZooDefs.Ids.OPEN_ACL_UNSAFE, CreateMode.PERSISTENT);
            await using var provider = CreateProvider(alreadyRunning ? new FastTimerClock() : TimeProvider.System);
            await observer.createAsync(path, [], ZooDefs.Ids.OPEN_ACL_UNSAFE, CreateMode.PERSISTENT);
            var owner = CreateClient();
            try
            {
                await owner.createAsync($"{path}/old-", [], ZooDefs.Ids.OPEN_ACL_UNSAFE, CreateMode.EPHEMERAL_SEQUENTIAL);
                if (alreadyRunning)
                    (await provider.GetCurrentCountAsync("abandoned", timeout)).ShouldBe(1);
            }
            finally
            {
                // Ending the session makes ZooKeeper reap the child without a provider release.
                await owner.closeAsync();
            }
            if (!alreadyRunning)
            {
                (await observer.getChildrenAsync(path)).Children.ShouldBeEmpty();
                (await provider.HealthCheckAsync()).ShouldBeTrue();
            }
            using var deadline = new CancellationTokenSource(timeout);
            while (await observer.existsAsync(path) != null)
                await Task.Delay(50, deadline.Token);
            (await observer.getChildrenAsync(root)).Children.ShouldBeEmpty();
        }
        finally
        {
            await observer.closeAsync();
        }
    }

    private ZooKeeperSemaphoreProvider CreateProvider(TimeProvider? clock = null) => new(
        Options.Create(new ZooKeeperSemaphoreOptions
        {
            ConnectionString = backend.ConnectionString,
            RootPath = root,
            SessionTimeout = timeout
        }), TestLogging.For<ZooKeeperSemaphoreProvider>(), clock ?? TimeProvider.System);

    private sealed class FastTimerClock : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(250));
    }

    private ZooKeeperClient CreateClient() =>
        new(backend.ConnectionString, (int)timeout.TotalMilliseconds, new NoOpWatcher());

    private sealed class NoOpWatcher : Watcher
    {
        public override Task process(WatchedEvent @event) => Task.CompletedTask;
    }
}
