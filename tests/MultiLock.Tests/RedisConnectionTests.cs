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
    public async Task Dispose_AfterTheConnect_ShouldCloseTheConnectionOnce()
    {
        // Arrange
        var multiplexer = new Mock<IConnectionMultiplexer>();
        var connection = new RedisConnection(() => Task.FromResult(multiplexer.Object));
        await connection.GetDatabaseAsync(Database);

        // Act
        connection.Dispose();
        connection.Dispose();
        await connection.DisposeAsync();

        // Assert - the close is asynchronous: the blocking Dispose of the multiplexer is not used
        multiplexer.Verify(m => m.DisposeAsync(), Times.Once);
        multiplexer.Verify(m => m.Dispose(), Times.Never);
        await Should.ThrowAsync<ObjectDisposedException>(async () => await connection.GetDatabaseAsync(Database));
    }

    [Fact]
    public async Task Dispose_WhileTheCloseIsInProgress_ShouldReturnWithoutWaiting()
    {
        // Arrange - the close does not complete until the test lets it
        var pendingClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var multiplexer = new Mock<IConnectionMultiplexer>();
        multiplexer.Setup(m => m.DisposeAsync()).Returns(new ValueTask(pendingClose.Task));
        var connection = new RedisConnection(() => Task.FromResult(multiplexer.Object));
        await connection.GetDatabaseAsync(Database);

        // Act - if Dispose waited for the close, this call would never return
        Task dispose = Task.Run(connection.Dispose);
        await dispose.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        multiplexer.Verify(m => m.DisposeAsync(), Times.Once);
        pendingClose.SetResult();
    }

    [Fact]
    public async Task DisposeAsync_WhileTheCloseIsInProgress_ShouldWaitForIt()
    {
        // Arrange
        var pendingClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var multiplexer = new Mock<IConnectionMultiplexer>();
        multiplexer.Setup(m => m.DisposeAsync()).Returns(new ValueTask(pendingClose.Task));
        var connection = new RedisConnection(() => Task.FromResult(multiplexer.Object));
        await connection.GetDatabaseAsync(Database);

        // Act
        Task dispose = connection.DisposeAsync().AsTask();
        bool completedBeforeClose = dispose.IsCompleted;
        pendingClose.SetResult();
        await dispose.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        completedBeforeClose.ShouldBeFalse();
    }

    [Fact]
    public async Task DisposeAsync_AfterDispose_ShouldWaitForTheSameClose()
    {
        // Arrange
        var pendingClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var multiplexer = new Mock<IConnectionMultiplexer>();
        multiplexer.Setup(m => m.DisposeAsync()).Returns(new ValueTask(pendingClose.Task));
        var connection = new RedisConnection(() => Task.FromResult(multiplexer.Object));
        await connection.GetDatabaseAsync(Database);
        connection.Dispose();

        // Act
        Task dispose = connection.DisposeAsync().AsTask();
        bool completedBeforeClose = dispose.IsCompleted;
        pendingClose.SetResult();
        await dispose.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        completedBeforeClose.ShouldBeFalse();
        multiplexer.Verify(m => m.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task Dispose_WhenTheCloseFails_ShouldReportTheErrorAndNotThrow()
    {
        // Arrange - the close fails after Dispose has returned
        var pendingClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var multiplexer = new Mock<IConnectionMultiplexer>();
        multiplexer.Setup(m => m.DisposeAsync()).Returns(new ValueTask(pendingClose.Task));
        var reported = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new RedisConnection(() => Task.FromResult(multiplexer.Object), reported.SetResult);
        await connection.GetDatabaseAsync(Database);

        // Act
        connection.Dispose();
        pendingClose.SetException(new InvalidOperationException("The close failed"));

        // Assert - nobody waits for the close, so the error must go to the handler and not be lost
        Exception error = await reported.Task.WaitAsync(TimeSpan.FromSeconds(10));
        error.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("The close failed");
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task DisposeAsync_WhenTheCloseFailsAtOnce_ShouldReportTheErrorAndNotThrow()
    {
        // Arrange
        var multiplexer = new Mock<IConnectionMultiplexer>();
        multiplexer.Setup(m => m.DisposeAsync()).Throws(new InvalidOperationException("The close failed"));
        Exception? reported = null;
        var connection = new RedisConnection(() => Task.FromResult(multiplexer.Object), ex => reported = ex);
        await connection.GetDatabaseAsync(Database);

        // Act
        await connection.DisposeAsync();

        // Assert
        reported.ShouldBeOfType<InvalidOperationException>();
    }

    [Fact]
    public async Task DisposeAsync_WhenTheCloseFailsAndThereIsNoErrorHandler_ShouldNotThrow()
    {
        // Arrange
        var multiplexer = new Mock<IConnectionMultiplexer>();
        multiplexer.Setup(m => m.DisposeAsync()).Returns(ValueTask.FromException(new InvalidOperationException("The close failed")));
        var connection = new RedisConnection(() => Task.FromResult(multiplexer.Object));
        await connection.GetDatabaseAsync(Database);

        // Act & Assert
        await connection.DisposeAsync();
        multiplexer.Verify(m => m.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task DisposeAsync_WhenTheErrorHandlerThrows_ShouldNotThrow()
    {
        // Arrange
        var multiplexer = new Mock<IConnectionMultiplexer>();
        multiplexer.Setup(m => m.DisposeAsync()).Returns(ValueTask.FromException(new InvalidOperationException("The close failed")));
        var connection = new RedisConnection(
            () => Task.FromResult(multiplexer.Object),
            _ => throw new InvalidOperationException("The handler failed"));
        await connection.GetDatabaseAsync(Database);

        // Act & Assert
        await connection.DisposeAsync();
        connection.Dispose();
    }

    [Fact]
    public async Task Dispose_WhileTheConnectIsInProgress_ShouldCloseTheConnectionWhenItCompletes()
    {
        // Arrange
        var multiplexer = new Mock<IConnectionMultiplexer>();
        var pendingConnect = new TaskCompletionSource<IConnectionMultiplexer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new RedisConnection(() => pendingConnect.Task);
        ValueTask<IDatabase> call = connection.GetDatabaseAsync(Database);

        // Act
        connection.Dispose();
        multiplexer.Verify(m => m.DisposeAsync(), Times.Never);
        pendingConnect.SetResult(multiplexer.Object);
        await connection.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        multiplexer.Verify(m => m.DisposeAsync(), Times.Once);
        await call.AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Dispose_WhenTheConnectInProgressFails_ShouldNotThrowAndNotReportAnError()
    {
        // Arrange
        var pendingConnect = new TaskCompletionSource<IConnectionMultiplexer>(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? reported = null;
        var connection = new RedisConnection(() => pendingConnect.Task, ex => reported = ex);
        ValueTask<IDatabase> call = connection.GetDatabaseAsync(Database);

        // Act
        connection.Dispose();
        pendingConnect.SetException(new InvalidOperationException("Redis is not available"));
        await connection.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        // Assert - the caller of GetDatabaseAsync gets the connect error; the close has nothing to report
        await Should.ThrowAsync<InvalidOperationException>(async () => await call);
        reported.ShouldBeNull();
    }

    [Fact]
    public async Task Dispose_WithoutAConnect_ShouldNotConnect()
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
        await connection.DisposeAsync();

        // Assert
        connectCount.ShouldBe(0);
    }
}
