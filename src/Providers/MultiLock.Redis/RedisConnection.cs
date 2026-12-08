using StackExchange.Redis;

namespace MultiLock.Redis;

/// <summary>
/// Opens the Redis connection on first use, without blocking a thread, and shares it between
/// all operations of one provider.
/// </summary>
/// <remarks>
/// A blocking connect holds a thread pool thread until Redis answers. When many providers connect
/// at the same moment, the thread pool has no thread left to read the answers, and the connect
/// and the commands after it time out.
/// </remarks>
internal sealed class RedisConnection : IDisposable
{
    private readonly Func<Task<IConnectionMultiplexer>> connect;
    private readonly object sync = new();
    private Task<IConnectionMultiplexer>? connection;
    private bool isDisposed;

    public RedisConnection(string connectionString)
        : this(async () => await ConnectionMultiplexer.ConnectAsync(connectionString).ConfigureAwait(false))
    {
    }

    internal RedisConnection(Func<Task<IConnectionMultiplexer>> connect)
    {
        this.connect = connect;
    }

    /// <summary>
    /// Gets the database, and connects first if there is no connection.
    /// A connect that failed is not kept: the next call connects again.
    /// </summary>
    public async ValueTask<IDatabase> GetDatabaseAsync(int database)
    {
        IConnectionMultiplexer multiplexer = await GetConnectionTask().ConfigureAwait(false);
        return multiplexer.GetDatabase(database);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Task<IConnectionMultiplexer>? current;
        lock (sync)
        {
            if (isDisposed) return;
            isDisposed = true;
            current = connection;
            connection = null;
        }

        // A connect that is still in progress is closed when it completes.
        current?.ContinueWith(
            static completed => completed.Result.Dispose(),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private Task<IConnectionMultiplexer> GetConnectionTask()
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(isDisposed, this);

            if (connection is null || connection.IsFaulted || connection.IsCanceled)
                connection = StartConnect();

            return connection;
        }
    }

    private Task<IConnectionMultiplexer> StartConnect()
    {
        try
        {
            return connect();
        }
        catch (Exception ex)
        {
            return Task.FromException<IConnectionMultiplexer>(ex);
        }
    }
}
