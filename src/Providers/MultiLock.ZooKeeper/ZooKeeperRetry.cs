using Microsoft.Extensions.Logging;
using org.apache.zookeeper;

namespace MultiLock.ZooKeeper;

/// <summary>
/// Retries ZooKeeper operations after a <see cref="KeeperException.ConnectionLossException"/>.
/// </summary>
/// <remarks>
/// ZooKeeper documents a connection loss as recoverable: the client reconnects and the session
/// stays valid, so the operation can be sent again. The result of the lost request is unknown: the
/// server may have applied it. Each caller must therefore only retry an operation that gives the
/// same result when it runs twice. A sequential create does not, so it has its own method,
/// <see cref="CreateSequentialAsync"/>. Other exceptions, such as
/// <see cref="KeeperException.SessionExpiredException"/>, are not retried.
/// </remarks>
internal sealed class ZooKeeperRetry
{
    private static readonly TimeSpan maxBackoff = TimeSpan.FromSeconds(30);

    private readonly int maxRetries;
    private readonly TimeSpan retryDelay;
    private readonly ILogger logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ZooKeeperRetry"/> class.
    /// </summary>
    /// <param name="maxRetries">How many times to retry an operation after a connection loss. 0 turns retries off.</param>
    /// <param name="retryDelay">The delay before the first retry. The delay doubles for each next retry.</param>
    /// <param name="logger">The logger for the retries.</param>
    internal ZooKeeperRetry(int maxRetries, TimeSpan retryDelay, ILogger logger)
    {
        this.maxRetries = maxRetries;
        this.retryDelay = retryDelay;
        this.logger = logger;
    }

    /// <summary>
    /// Runs <paramref name="operation"/>, and runs it again after a connection loss.
    /// </summary>
    internal async Task<T> ExecuteAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return await operation().ConfigureAwait(false);
            }
            catch (KeeperException.ConnectionLossException ex) when (attempt < maxRetries)
            {
                await WaitBeforeRetryAsync(ex, attempt, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Runs <paramref name="operation"/>, and runs it again after a connection loss.
    /// </summary>
    internal Task ExecuteAsync(Func<Task> operation, CancellationToken cancellationToken) =>
        ExecuteAsync(async () =>
        {
            await operation().ConfigureAwait(false);
            return true;
        }, cancellationToken);

    /// <summary>
    /// Creates a sequential node, and makes sure that a retry after a connection loss does not
    /// create a second node.
    /// </summary>
    /// <param name="parentPath">The path of the parent node.</param>
    /// <param name="prefix">
    /// The name of the node without the sequence number. It must be unique, for example with a
    /// GUID in it, because a retry takes a child whose name starts with this prefix as the node
    /// that the lost request created.
    /// </param>
    /// <param name="create">Creates the node at the given path and returns the path of the created node.</param>
    /// <param name="getChildren">Returns the names of the children of the given path.</param>
    /// <returns>The path of the created node.</returns>
    /// <remarks>
    /// This method takes no cancellation token. The server may have applied a lost create, so a
    /// cancel between retries would leave a node that the caller does not know about.
    /// </remarks>
    internal async Task<string> CreateSequentialAsync(
        string parentPath,
        string prefix,
        Func<string, Task<string>> create,
        Func<string, Task<List<string>>> getChildren)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (attempt > 0)
                {
                    // The server may have created the node before the connection was lost. Take that
                    // node, so that the client does not hold two nodes.
                    string? created = (await getChildren(parentPath).ConfigureAwait(false))
                        .FirstOrDefault(child => child.StartsWith(prefix, StringComparison.Ordinal));
                    if (created != null)
                        return $"{parentPath}/{created}";
                }

                return await create($"{parentPath}/{prefix}").ConfigureAwait(false);
            }
            catch (KeeperException.ConnectionLossException ex) when (attempt < maxRetries)
            {
                await WaitBeforeRetryAsync(ex, attempt, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Reads the data of a node, changes it, and writes it back with a version check. After a
    /// connection loss or a version conflict, the read and the write run again together.
    /// </summary>
    /// <param name="read">Reads the data of the node and returns it with the version of the node.</param>
    /// <param name="update">
    /// Returns the new data for the data that <paramref name="read"/> returned, or <see langword="null"/>
    /// to leave the node as it is.
    /// </param>
    /// <param name="write">Writes the given data to the node if the node has the given version.</param>
    /// <param name="cancellationToken">Cancels the wait before a retry after a connection loss.</param>
    /// <returns>
    /// <see cref="ZooKeeperDataUpdate.Updated"/> when the new data was written,
    /// <see cref="ZooKeeperDataUpdate.Skipped"/> when <paramref name="update"/> returned <see langword="null"/>, and
    /// <see cref="ZooKeeperDataUpdate.NoNode"/> when the node does not exist.
    /// </returns>
    /// <remarks>
    /// A write that is lost in a connection loss may have been applied, and another write may change the
    /// node between the read and the write. In both cases the version of the node changed, so a retry
    /// of only the write would fail. The read and the write therefore run again together. A version
    /// conflict is repeated at most <see cref="MaxVersionConflicts"/> times, and the last
    /// <see cref="KeeperException.BadVersionException"/> is then thrown.
    /// </remarks>
    internal Task<ZooKeeperDataUpdate> UpdateDataAsync(
        Func<Task<(byte[] Data, int Version)>> read,
        Func<byte[], byte[]?> update,
        Func<byte[], int, Task> write,
        CancellationToken cancellationToken)
    {
        // Count the conflicts over all connection-loss retries, so that the limit is for the whole update.
        int conflicts = 0;
        return ExecuteAsync(async () =>
        {
            for (; ; conflicts++)
            {
                try
                {
                    (byte[] data, int version) = await read().ConfigureAwait(false);
                    byte[]? newData = update(data);
                    if (newData == null)
                        return ZooKeeperDataUpdate.Skipped;

                    await write(newData, version).ConfigureAwait(false);
                    return ZooKeeperDataUpdate.Updated;
                }
                catch (KeeperException.NoNodeException)
                {
                    return ZooKeeperDataUpdate.NoNode;
                }
                catch (KeeperException.BadVersionException ex) when (conflicts < MaxVersionConflicts)
                {
                    logger.LogDebug(ex, "ZooKeeper node changed between the read and the write. Reading it again (conflict {Conflict} of {MaxConflicts})",
                        conflicts + 1, MaxVersionConflicts);
                }
            }
        }, cancellationToken);
    }

    /// <summary>
    /// How many version conflicts <see cref="UpdateDataAsync"/> handles before it gives up.
    /// </summary>
    internal const int MaxVersionConflicts = 5;

    /// <summary>
    /// Gets the delay before retry number <paramref name="attempt"/> + 1: the retry delay, doubled
    /// for each earlier retry, and at most 30 seconds (or the retry delay, if that is longer).
    /// </summary>
    internal TimeSpan GetDelay(int attempt)
    {
        TimeSpan cap = retryDelay > maxBackoff ? retryDelay : maxBackoff;
        double milliseconds = retryDelay.TotalMilliseconds * Math.Pow(2, attempt);
        return milliseconds >= cap.TotalMilliseconds ? cap : TimeSpan.FromMilliseconds(milliseconds);
    }

    private Task WaitBeforeRetryAsync(KeeperException.ConnectionLossException ex, int attempt, CancellationToken cancellationToken)
    {
        TimeSpan delay = GetDelay(attempt);
        logger.LogWarning(ex, "ZooKeeper connection lost. Retrying the operation in {Delay} (retry {Retry} of {MaxRetries})",
            delay, attempt + 1, maxRetries);
        // The delay waits for the client to reconnect, not for lease time, so it uses real time
        // and not the injected TimeProvider.
        return Task.Delay(delay, cancellationToken);
    }
}

/// <summary>
/// The result of <see cref="ZooKeeperRetry.UpdateDataAsync"/>.
/// </summary>
internal enum ZooKeeperDataUpdate
{
    /// <summary>The new data was written.</summary>
    Updated,

    /// <summary>The update returned no data, so the node was not changed.</summary>
    Skipped,

    /// <summary>The node does not exist.</summary>
    NoNode,
}
