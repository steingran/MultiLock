namespace MultiLock;

/// <summary>
/// Configuration options for a <see cref="ISemaphoreFactory"/>: semaphores on keys that are known only at run time.
/// </summary>
/// <remarks>
/// The options apply to each key of the factory. All instances of the application that use the same backend and
/// the same <see cref="Name"/> share the semaphore of each key, so give them the same <see cref="MaxCount"/>.
/// </remarks>
public sealed class SemaphoreFactoryOptions
{
    /// <summary>
    /// The maximum length of <see cref="Name"/>.
    /// </summary>
    public const int MaxNameLength = 100;

    private const int maxHolderIdPrefixLength = 200;

    /// <summary>
    /// Gets or sets the name of the factory. It is the namespace of the keys: the semaphore of the key
    /// <c>123</c> in the factory <c>orders</c> has the semaphore name <c>orders.123</c> in the store.
    /// </summary>
    /// <remarks>
    /// Only lowercase letters (a-z), digits, underscores and hyphens are allowed, at most
    /// <see cref="MaxNameLength"/> characters, and not a device name that Windows reserves (<c>con</c>,
    /// <c>nul</c>, <c>com1</c> and so on). The dependency injection methods set the name to the name of the
    /// registration.
    /// </remarks>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the maximum number of concurrent holders of the semaphore of each key.
    /// Default is 1: a distributed lock on each key.
    /// </summary>
    public int MaxCount { get; set; } = 1;

    /// <summary>
    /// Gets or sets the first part of the holder ID of each lease. Each lease gets its own holder ID: this
    /// value, a hyphen and a unique suffix. If not specified, the machine name and a random value are used.
    /// </summary>
    public string? HolderId { get; set; }

    /// <summary>
    /// Gets or sets the interval between heartbeats that renew a lease.
    /// Default is 10 seconds.
    /// </summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets or sets the time after which a lease expires in the store if no heartbeat renews it.
    /// Default is 30 seconds.
    /// </summary>
    public TimeSpan HeartbeatTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets the interval between acquisition attempts while a caller waits for a key that another
    /// process holds. A random part of up to 20 percent is added to each wait, so that waiting processes do
    /// not all try at the same time. Default is 500 milliseconds.
    /// </summary>
    /// <remarks>
    /// Callers in the same process that wait for the same key do not poll the store: they wait in the process,
    /// and one of them continues at once when a lease of this factory on the key is released.
    /// </remarks>
    public TimeSpan AcquisitionInterval { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Gets or sets the maximum number of retry attempts for transient failures of the store.
    /// Default is 3.
    /// </summary>
    public int MaxRetryAttempts { get; set; } = 3;

    /// <summary>
    /// Gets or sets the base delay for exponential backoff retries.
    /// Default is 100 milliseconds.
    /// </summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Gets or sets the maximum delay for exponential backoff retries.
    /// Default is 5 seconds.
    /// </summary>
    public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets or sets optional metadata to store with each lease.
    /// </summary>
    public Dictionary<string, string> Metadata { get; set; } = new();

    /// <summary>
    /// Gets or sets a value indicating whether to enable detailed logging.
    /// Default is false.
    /// </summary>
    public bool EnableDetailedLogging { get; set; }

    /// <summary>
    /// Validates the options and throws if invalid.
    /// </summary>
    /// <exception cref="ArgumentException">Thrown when options are invalid.</exception>
    public void Validate()
    {
        SemaphoreKeyEncoder.ValidateFactoryName(Name, nameof(Name));
        ParameterValidation.ValidateMaxCount(MaxCount, nameof(MaxCount));

        if (HolderId != null)
        {
            ParameterValidation.ValidateHolderId(HolderId, nameof(HolderId));

            // Each lease appends a hyphen and a 32-character suffix, and the result must be a valid holder ID.
            if (HolderId.Length > maxHolderIdPrefixLength)
                throw new ArgumentException($"Holder ID cannot exceed {maxHolderIdPrefixLength} characters.", nameof(HolderId));
        }

        ParameterValidation.ValidateMetadata(Metadata, nameof(Metadata));

        if (HeartbeatInterval <= TimeSpan.Zero)
            throw new ArgumentException("Heartbeat interval must be positive.", nameof(HeartbeatInterval));

        if (HeartbeatTimeout <= TimeSpan.Zero)
            throw new ArgumentException("Heartbeat timeout must be positive.", nameof(HeartbeatTimeout));

        if (HeartbeatTimeout <= HeartbeatInterval)
            throw new ArgumentException("Heartbeat timeout must be greater than heartbeat interval.", nameof(HeartbeatTimeout));

        ParameterValidation.ValidateSlotTimeout(HeartbeatTimeout, nameof(HeartbeatTimeout));

        if (AcquisitionInterval <= TimeSpan.Zero)
            throw new ArgumentException("Acquisition interval must be positive.", nameof(AcquisitionInterval));

        if (MaxRetryAttempts < 0)
            throw new ArgumentException("Max retry attempts cannot be negative.", nameof(MaxRetryAttempts));

        if (RetryBaseDelay <= TimeSpan.Zero)
            throw new ArgumentException("Retry base delay must be positive.", nameof(RetryBaseDelay));

        if (RetryMaxDelay <= TimeSpan.Zero)
            throw new ArgumentException("Retry max delay must be positive.", nameof(RetryMaxDelay));

        if (RetryMaxDelay < RetryBaseDelay)
            throw new ArgumentException("Retry max delay must be greater than or equal to retry base delay.", nameof(RetryMaxDelay));
    }
}
