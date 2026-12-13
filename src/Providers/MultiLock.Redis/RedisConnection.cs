using StackExchange.Redis;

namespace MultiLock.Redis;

/// <summary>
/// Opens the Redis connection on first use, without blocking a thread, and shares it between
/// all operations of one provider.
/// </summary>
/// <remarks>
/// <para>
/// A blocking connect holds a thread pool thread until Redis answers. When many providers connect
/// at the same moment, the thread pool has no thread left to read the answers, and the connect
/// and the commands after it time out.
/// </para>
/// <para>
/// The same applies to the close: <c>ConnectionMultiplexer.Dispose()</c> holds its thread until
/// the connection is closed. For that reason this class always closes the connection with
/// <c>DisposeAsync</c>. <see cref="Dispose"/> starts the close and returns at once;
/// <see cref="DisposeAsync"/> waits for it.
/// </para>
/// </remarks>
internal sealed class RedisConnection : IDisposable, IAsyncDisposable
{
    private readonly Func<Task<IConnectionMultiplexer>> connect;
    private readonly Action<Exception>? onCloseError;
    private readonly object sync = new();
    private Task<IConnectionMultiplexer>? connection;
    private Task? close;

    /// <param name="connectionString">The Redis connection string.</param>
    /// <param name="onCloseError">Called when the close of the connection fails. The error is not thrown.</param>
    public RedisConnection(string connectionString, Action<Exception>? onCloseError = null)
        : this(async () => await ConnectionMultiplexer.ConnectAsync(connectionString).ConfigureAwait(false), onCloseError)
    {
    }

    internal RedisConnection(Func<Task<IConnectionMultiplexer>> connect, Action<Exception>? onCloseError = null)
    {
        this.connect = connect;
        this.onCloseError = onCloseError;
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

    /// <summary>
    /// Starts the close of the connection and returns without waiting for it.
    /// A connect that is still in progress is closed when it completes.
    /// </summary>
    public void Dispose() => StartClose();

    /// <summary>
    /// Closes the connection and waits until it is closed.
    /// </summary>
    public async ValueTask DisposeAsync() => await StartClose().ConfigureAwait(false);

    private Task StartClose()
    {
        lock (sync)
        {
            if (close is not null)
                return close;

            Task<IConnectionMultiplexer>? current = connection;
            connection = null;
            close = current is null ? Task.CompletedTask : CloseAsync(current);
            return close;
        }
    }

    // Never throws: Dispose does not wait for this task, so an exception here would be lost
    // without notice, or reported much later as an unobserved task exception.
    private async Task CloseAsync(Task<IConnectionMultiplexer> current)
    {
        IConnectionMultiplexer multiplexer;
        try
        {
            multiplexer = await current.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The connect failed, so there is no connection to close. The caller of
            // GetDatabaseAsync got this error.
            return;
        }

        try
        {
            await multiplexer.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                onCloseError?.Invoke(ex);
            }
            catch (Exception)
            {
                // The error handler itself failed. There is nothing more to do.
            }
        }
    }

    private Task<IConnectionMultiplexer> GetConnectionTask()
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(close is not null, this);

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
