namespace MultiLock.ZooKeeper;

/// <summary>
/// Configuration options for the ZooKeeper leader election provider.
/// </summary>
public sealed class ZooKeeperLeaderElectionOptions
{
    /// <summary>
    /// Gets or sets the ZooKeeper connection string.
    /// Default is "localhost:2181".
    /// </summary>
    public string ConnectionString { get; set; } = "localhost:2181";

    /// <summary>
    /// Gets or sets the root path for leader election nodes in ZooKeeper.
    /// Default is "/leader-election".
    /// </summary>
    public string RootPath { get; set; } = "/leader-election";

    /// <summary>
    /// Gets or sets the session timeout for ZooKeeper connections.
    /// The ZooKeeper provider uses this value instead of
    /// <see cref="LeaderElectionOptions.LockTimeout"/>, which is ignored by this provider.
    /// Default is 30 seconds.
    /// </summary>
    public TimeSpan SessionTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets the connection timeout for ZooKeeper connections.
    /// Default is 10 seconds.
    /// </summary>
    public TimeSpan ConnectionTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets or sets how many times an operation is retried after a ZooKeeper connection loss.
    /// The client reconnects and keeps its session after a connection loss, so the operation can be
    /// sent again. 0 turns retries off.
    /// Default is 3 retries with exponential backoff.
    /// </summary>
    public int MaxRetries { get; set; } = 3;

    /// <summary>
    /// Gets or sets the delay before the first retry after a connection loss. The delay doubles for
    /// each next retry.
    /// Default is 1 second.
    /// </summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Gets or sets a value indicating whether to automatically create the root path if it doesn't exist.
    /// Default is true.
    /// </summary>
    public bool AutoCreateRootPath { get; set; } = true;

    /// <summary>
    /// Validates the configuration options.
    /// </summary>
    /// <exception cref="ArgumentException">Thrown when configuration is invalid.</exception>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ConnectionString))
        {
            throw new ArgumentException("Connection string cannot be null or empty.", nameof(ConnectionString));
        }

        if (string.IsNullOrWhiteSpace(RootPath))
        {
            throw new ArgumentException("Root path cannot be null or empty.", nameof(RootPath));
        }

        if (!RootPath.StartsWith("/"))
        {
            throw new ArgumentException("Root path must start with '/'.", nameof(RootPath));
        }

        if (SessionTimeout <= TimeSpan.Zero || SessionTimeout > TimeSpan.FromMinutes(60))
        {
            throw new ArgumentException("Session timeout must be greater than 0 and at most 60 minutes.", nameof(SessionTimeout));
        }

        if (ConnectionTimeout <= TimeSpan.Zero || ConnectionTimeout > TimeSpan.FromMinutes(10))
        {
            throw new ArgumentException("Connection timeout must be greater than 0 and at most 10 minutes.", nameof(ConnectionTimeout));
        }

        if (MaxRetries < 0 || MaxRetries > 10)
        {
            throw new ArgumentException("Max retries must be between 0 and 10.", nameof(MaxRetries));
        }

        if (RetryDelay < TimeSpan.Zero || RetryDelay > TimeSpan.FromMinutes(5))
        {
            throw new ArgumentException("Retry delay must be between 0 and 5 minutes.", nameof(RetryDelay));
        }
    }
}
