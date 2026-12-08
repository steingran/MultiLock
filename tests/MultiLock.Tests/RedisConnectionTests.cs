using Moq;
using MultiLock.Redis;
using Shouldly;
using StackExchange.Redis;
using Xunit;

namespace MultiLock.Tests;

/// <summary>
/// Tests that the Redis providers connect on first use without blocking, share one connection,
/// and connect again after a connect that failed.
/// </summary>
public class RedisConnectionTests
{
    private const int Database = 3;

    [Fact]
    public async Task GetDatabaseAsync_WhenCalledManyTimesAtOnce_ShouldConnectOnce()
    {
        // Arrange - the connect does not complete until the test lets it
        var multiplexer = new Mock<IConnectionMultiplexer>();
        var database = new Mock<IDatabase>();
        multiplexer.Setup(m => m.GetDatabase(Database, null)).Returns(database.Object);
        var pendingConnect = new TaskCompletionSource<IConnectionMultiplexer>(TaskCreationOptions.RunContinuationsAsynchronously);
        int connectCount = 0;
        using var connection = new RedisConnection(() =>
        {
            Interlocked.Increment(ref connectCount);
            return pendingConnect.Task;
        });

        // Act
        Task<IDatabase>[] calls = Enumerable.Range(0, 10)
            .Select(_ => Task.Run(async () => await connection.GetDatabaseAsync(Database)))
            .ToArray();
        await Task.Delay(50);
        bool completedBeforeConnect = calls.Any(c => c.IsCompleted);
        pendingConnect.SetResult(multiplexer.Object);
        IDatabase[] databases = await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        completedBeforeConnect.ShouldBeFalse();
        connectCount.ShouldBe(1);
        databases.ShouldAllBe(d => ReferenceEquals(d, database.Object));
    }

    [Fact]
    public async Task GetDatabaseAsync_WhileTheConnectIsInProgress_ShouldNotBlockTheCaller()
    {
        // Arrange
        var pendingConnect = new TaskCompletionSource<IConnectionMultiplexer>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var connection = new RedisConnection(() => pendingConnect.Task);

        // Act - the call must return a pending task, not hold the thread until Redis answers
        ValueTask<IDatabase> call = connection.GetDatabaseAsync(Database);

        // Assert
        call.IsCompleted.ShouldBeFalse();
        pendingConnect.SetResult(new Mock<IConnectionMultiplexer>().Object);
        await call.AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task GetDatabaseAsync_AfterAConnectThatFailed_ShouldConnectAgain()
    {
        // Arrange
        var multiplexer = new Mock<IConnectionMultiplexer>();
        var database = new Mock<IDatabase>();
        multiplexer.Setup(m => m.GetDatabase(Database, null)).Returns(database.Object);
        int connectCount = 0;
        using var connection = new RedisConnection(() =>
            Interlocked.Increment(ref connectCount) == 1
                ? Task.FromException<IConnectionMultiplexer>(new InvalidOperationException("Redis is not available"))
                : Task.FromResult(multiplexer.Object));

        // Act
        InvalidOperationException failure = await Should.ThrowAsync<InvalidOperationException>(
            async () => await connection.GetDatabaseAsync(Database));
        IDatabase result = await connection.GetDatabaseAsync(Database);
        await connection.GetDatabaseAsync(Database);

        // Assert
        failure.Message.ShouldBe("Redis is not available");
        result.ShouldBeSameAs(database.Object);
        connectCount.ShouldBe(2);
    }

    [Fact]
    public async Task GetDatabaseAsync_WhenTheConnectThrowsAtOnce_ShouldReturnTheErrorAndConnectAgain()
    {
        // Arrange
        var multiplexer = new Mock<IConnectionMultiplexer>();
        int connectCount = 0;
        using var connection = new RedisConnection(() =>
            Interlocked.Increment(ref connectCount) == 1
                ? throw new ArgumentException("The connection string is not valid")
                : Task.FromResult(multiplexer.Object));

        // Act & Assert
        await Should.ThrowAsync<ArgumentException>(async () => await connection.GetDatabaseAsync(Database));
        await connection.GetDatabaseAsync(Database);
        connectCount.ShouldBe(2);
    }

    [Fact]
    public async Task Dispose_AfterTheConnect_ShouldCloseTheConnection()
    {
        // Arrange
        var multiplexer = new Mock<IConnectionMultiplexer>();
        var connection = new RedisConnection(() => Task.FromResult(multiplexer.Object));
        await connection.GetDatabaseAsync(Database);

        // Act
        connection.Dispose();
        connection.Dispose();

        // Assert
        multiplexer.Verify(m => m.Dispose(), Times.Once);
        await Should.ThrowAsync<ObjectDisposedException>(async () => await connection.GetDatabaseAsync(Database));
    }

    [Fact]
    public async Task Dispose_WhileTheConnectIsInProgress_ShouldCloseTheConnectionWhenItCompletes()
    {
        // Arrange
        var multiplexer = new Mock<IConnectionMultiplexer>();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        multiplexer.Setup(m => m.Dispose()).Callback(() => closed.SetResult());
        var pendingConnect = new TaskCompletionSource<IConnectionMultiplexer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new RedisConnection(() => pendingConnect.Task);
        ValueTask<IDatabase> call = connection.GetDatabaseAsync(Database);

        // Act
        connection.Dispose();
        closed.Task.IsCompleted.ShouldBeFalse();
        pendingConnect.SetResult(multiplexer.Object);

        // Assert
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await call.AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Dispose_WithoutAConnect_ShouldNotConnect()
    {
        // Arrange
        int connectCount = 0;
        var connection = new RedisConnection(() =>
        {
            connectCount++;
            return Task.FromResult(new Mock<IConnectionMultiplexer>().Object);
        });

        // Act
        connection.Dispose();

        // Assert
        connectCount.ShouldBe(0);
    }
}
