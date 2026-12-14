using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiLock.ZooKeeper;
using org.apache.zookeeper;
using Shouldly;
using Xunit;
using ZooKeeperClient = org.apache.zookeeper.ZooKeeper;

namespace MultiLock.IntegrationTests;

[Collection("ZooKeeper")]
public class ZooKeeperSemaphoreIntegrationTests : IAsyncLifetime
{
    private static readonly string ConnectionString =
        Environment.GetEnvironmentVariable("MULTILOCK_ZOOKEEPER_CONNECTION") ?? "localhost:2181";
    private readonly ILoggerFactory loggerFactory;
    private readonly ILogger<ZooKeeperSemaphoreProvider> logger;
    private readonly string rootPath;

    public ZooKeeperSemaphoreIntegrationTests()
    {
        loggerFactory = LoggerFactory.Create(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Warning));
        logger = loggerFactory.CreateLogger<ZooKeeperSemaphoreProvider>();
        rootPath = $"/test-semaphore-{Guid.NewGuid():N}";
    }

    public async Task InitializeAsync()
    {
        if (!await IsZooKeeperAvailableAsync())
            throw new InvalidOperationException("ZooKeeper is not available. Make sure ZooKeeper is running on localhost:2181");
    }

    public Task DisposeAsync()
    {
        loggerFactory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task HealthCheck_WithZooKeeper_ShouldReturnTrue()
    {
        // Arrange
        var options = CreateOptions();
        using var provider = new ZooKeeperSemaphoreProvider(Options.Create(options), logger);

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
        using var provider = new ZooKeeperSemaphoreProvider(Options.Create(options), logger);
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
        using var provider = new ZooKeeperSemaphoreProvider(Options.Create(options), logger);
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
        using var provider = new ZooKeeperSemaphoreProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string> { { "key", "value" } };

        (await provider.TryAcquireAsync("test-semaphore", "holder-1", 3, metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue("initial acquire should succeed");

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
        using var provider = new ZooKeeperSemaphoreProvider(Options.Create(options), logger);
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
        using var provider = new ZooKeeperSemaphoreProvider(Options.Create(options), logger);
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
        using var provider = new ZooKeeperSemaphoreProvider(Options.Create(options), logger);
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
    public async Task IsHoldingAsync_InAnotherInstance_ShouldSeeTheHolder()
    {
        // Two provider instances stand for two processes, each with its own ZooKeeper session.
        var options = CreateOptions();
        await using var holder = new ZooKeeperSemaphoreProvider(Options.Create(options), logger);
        await using var other = new ZooKeeperSemaphoreProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string>();

        (await other.IsHoldingAsync("shared-semaphore", "holder-1")).ShouldBeFalse("the semaphore was never used");
        (await holder.TryAcquireAsync("shared-semaphore", "holder-1", 2, metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();

        (await other.IsHoldingAsync("shared-semaphore", "holder-1")).ShouldBeTrue("another instance must see the holder");
        (await holder.IsHoldingAsync("shared-semaphore", "holder-1")).ShouldBeTrue("the instance that acquired must see the holder");
        (await other.IsHoldingAsync("shared-semaphore", "holder-2")).ShouldBeFalse();

        await holder.ReleaseAsync("shared-semaphore", "holder-1");

        (await other.IsHoldingAsync("shared-semaphore", "holder-1")).ShouldBeFalse("the holder released its slot");
        (await holder.IsHoldingAsync("shared-semaphore", "holder-1")).ShouldBeFalse("the holder released its slot");
    }

    [Fact]
    public async Task IsHoldingAsync_ShouldMatchTheWholeHolderId()
    {
        // Node names start with the holder ID, and IDs can contain hyphens: "holder" must not match "holder-1".
        var options = CreateOptions();
        await using var holder = new ZooKeeperSemaphoreProvider(Options.Create(options), logger);
        await using var other = new ZooKeeperSemaphoreProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string>();

        (await holder.TryAcquireAsync("prefix-semaphore", "holder-1", 2, metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();

        (await other.IsHoldingAsync("prefix-semaphore", "holder")).ShouldBeFalse();
        (await other.IsHoldingAsync("prefix-semaphore", "holder-10")).ShouldBeFalse();
        (await other.IsHoldingAsync("prefix-semaphore", "holder-1")).ShouldBeTrue();
    }

    [Fact]
    public async Task IsHoldingAsync_AfterTheHolderSessionEnds_ShouldReturnFalse()
    {
        // A holder node of another process, created with its own ZooKeeper session. Closing that session
        // makes the server delete the ephemeral node: no provider releases the slot.
        var options = CreateOptions();
        await using var other = new ZooKeeperSemaphoreProvider(Options.Create(options), logger);
        (await other.HealthCheckAsync()).ShouldBeTrue();

        string semaphorePath = $"{rootPath}/session-semaphore";
        var owner = new ZooKeeperClient(ConnectionString, 30_000, new NoOpWatcher());
        try
        {
            using (var connected = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            {
                while (owner.getState() != ZooKeeperClient.States.CONNECTED)
                    await Task.Delay(50, connected.Token);
            }

            await owner.createAsync(semaphorePath, [], ZooDefs.Ids.OPEN_ACL_UNSAFE, CreateMode.PERSISTENT);
            byte[] data = Encoding.UTF8.GetBytes("{\"HolderId\":\"holder-1\"}");
            await owner.createAsync($"{semaphorePath}/holder-1-{Guid.NewGuid():N}-", data, ZooDefs.Ids.OPEN_ACL_UNSAFE, CreateMode.EPHEMERAL_SEQUENTIAL);

            (await other.IsHoldingAsync("session-semaphore", "holder-1")).ShouldBeTrue("another process holds a slot");
        }
        finally
        {
            await owner.closeAsync();
        }

        (await other.IsHoldingAsync("session-semaphore", "holder-1")).ShouldBeFalse("the session of the holder ended");
        (await other.GetCurrentCountAsync("session-semaphore", TimeSpan.FromMinutes(5))).ShouldBe(0);
    }

    [Fact]
    public async Task TryAcquireWithFencingTokenAsync_ShouldIssueIncreasingTokens()
    {
        // Two provider instances stand for two processes, each with its own ZooKeeper session.
        var options = CreateOptions();
        await using var provider1 = new ZooKeeperSemaphoreProvider(Options.Create(options), logger);
        await using var provider2 = new ZooKeeperSemaphoreProvider(Options.Create(options), logger);

        await FencingTokenScenario.ShouldIssueIncreasingTokensAsync(provider1, provider2, "fencing-semaphore");
    }

    private ZooKeeperSemaphoreOptions CreateOptions() => new()
    {
        ConnectionString = ConnectionString,
        RootPath = rootPath,
        SessionTimeout = TimeSpan.FromSeconds(30),
        ConnectionTimeout = TimeSpan.FromSeconds(10),
        AutoCreateRootPath = true
    };

    private async Task<bool> IsZooKeeperAvailableAsync()
    {
        try
        {
            var options = CreateOptions();
            using var provider = new ZooKeeperSemaphoreProvider(Options.Create(options), logger);
            return await provider.HealthCheckAsync();
        }
        catch
        {
            return false;
        }
    }

    private sealed class NoOpWatcher : Watcher
    {
        public override Task process(WatchedEvent @event) => Task.CompletedTask;
    }
}
