namespace MultiLock;

/// <summary>
/// Configuration options for leader election.
/// </summary>
public sealed class LeaderElectionOptions
{
    /// <summary>
    /// Gets or sets the unique identifier for this participant in the election.
    /// If not specified, a unique identifier will be generated.
    /// </summary>
    public string? ParticipantId { get; set; }

    /// <summary>
    /// Gets or sets the name of the election group.
    /// Multiple elections can run simultaneously with different group names.
    /// </summary>
    public string ElectionGroup { get; set; } = "default";

    /// <summary>
    /// Gets or sets the interval between heartbeat updates when this instance is the leader.
    /// Must be less than <see cref="LockTimeout"/>, and should be at most half of it.
    /// Default is 10 seconds.
    /// </summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// This property has no effect. Use <see cref="LockTimeout"/> to set how long after the last
    /// heartbeat a leader is considered expired.
    /// </summary>
    /// <remarks>
    /// This property is kept only for binary compatibility. It is not used by the service or by any provider,
    /// and it is not validated.
    /// </remarks>
    [Obsolete("HeartbeatTimeout has no effect. Use LockTimeout to set how long after the last heartbeat a leader is considered expired.")]
    public TimeSpan HeartbeatTimeout { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>
    /// Gets or sets the interval between election attempts when no leader is present.
    /// Default is 10 seconds.
    /// </summary>
    public TimeSpan ElectionInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets or sets the lease expiry: how long after the last heartbeat the current leader is considered
    /// expired, so that another participant can take over leadership.
    /// This is not a time to wait for a lock.
    /// Must be greater than <see cref="HeartbeatInterval"/>, and should be at least 2 times
    /// <see cref="HeartbeatInterval"/> so that a late or failed heartbeat does not cause a healthy leader
    /// to be replaced. Default is 30 seconds (3 heartbeats at the default <see cref="HeartbeatInterval"/>).
    /// </summary>
    /// <remarks>
    /// The service passes this value to the provider as the lock timeout. The InMemory, FileSystem, PostgreSQL
    /// and SQL Server providers use it as the expiry. The Redis, Azure Blob Storage, Consul and ZooKeeper
    /// providers ignore it and use their own lease, session TTL or session timeout setting.
    /// </remarks>
    public TimeSpan LockTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets the maximum number of retry attempts for transient failures.
    /// Default is 3.
    /// </summary>
    public int MaxRetryAttempts { get; set; } = 3;

    /// <summary>
    /// Gets or sets the base delay for exponential backoff retry strategy.
    /// Default is 1 second.
    /// </summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Gets or sets the maximum delay for exponential backoff retry strategy.
    /// Default is 30 seconds.
    /// </summary>
    public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets optional metadata to associate with this participant when it becomes leader.
    /// </summary>
    public Dictionary<string, string> Metadata { get; set; } = new();

    /// <summary>
    /// Gets or sets a value indicating whether to automatically start the election process
    /// when the service is started. Default is true.
    /// </summary>
    /// <remarks>
    /// When <c>true</c>, <see cref="ILeaderElectionService.StartAsync"/> makes this instance participate in the
    /// election: it tries to acquire leadership and keeps trying on the <see cref="ElectionInterval"/>, also after
    /// leadership is lost or released. When <c>false</c>, <see cref="ILeaderElectionService.StartAsync"/> does not
    /// contact the provider and starts no timer. Leadership is then taken only when the application calls
    /// <see cref="ILeaderElectionService.TryAcquireLeadershipAsync"/>. The service keeps that leadership with
    /// heartbeats, but when it is lost or released the instance does not try again by itself.
    /// </remarks>
    public bool AutoStart { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether to enable detailed logging.
    /// Default is false.
    /// </summary>
    public bool EnableDetailedLogging { get; set; } = false;

    /// <summary>
    /// Validates the configuration options.
    /// </summary>
    /// <exception cref="ArgumentException">Thrown when configuration is invalid.</exception>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ElectionGroup))
        {
            throw new ArgumentException("Election group cannot be null or empty.", nameof(ElectionGroup));
        }

        if (HeartbeatInterval <= TimeSpan.Zero)
        {
            throw new ArgumentException("Heartbeat interval must be positive.", nameof(HeartbeatInterval));
        }

        if (ElectionInterval <= TimeSpan.Zero)
        {
            throw new ArgumentException("Election interval must be positive.", nameof(ElectionInterval));
        }

        if (LockTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentException("Lock timeout must be positive.", nameof(LockTimeout));
        }

        if (LockTimeout <= HeartbeatInterval)
        {
            throw new ArgumentException(
                $"Lock timeout ({LockTimeout}) must be greater than heartbeat interval ({HeartbeatInterval}). " +
                "Otherwise another participant can take over from a healthy leader before its next heartbeat. " +
                "Set LockTimeout to at least 2 times HeartbeatInterval.",
                nameof(LockTimeout));
        }

        if (MaxRetryAttempts < 0)
        {
            throw new ArgumentException("Max retry attempts cannot be negative.", nameof(MaxRetryAttempts));
        }

        if (RetryBaseDelay <= TimeSpan.Zero)
        {
            throw new ArgumentException("Retry base delay must be positive.", nameof(RetryBaseDelay));
        }

        if (RetryMaxDelay < RetryBaseDelay)
        {
            throw new ArgumentException("Retry max delay must be greater than or equal to base delay.", nameof(RetryMaxDelay));
        }
    }
}
