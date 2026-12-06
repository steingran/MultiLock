namespace MultiLock;

/// <summary>
/// Configuration options for the distributed semaphore service.
/// </summary>
public sealed class SemaphoreOptions
{
    /// <summary>
    /// Gets or sets the unique identifier for this participant.
    /// If not specified, a GUID will be generated.
    /// </summary>
    public string? HolderId { get; set; }

    /// <summary>
    /// Gets or sets the name of the semaphore.
    /// This identifies the shared resource being coordinated.
    /// </summary>
    public string SemaphoreName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the maximum number of concurrent holders allowed.
    /// Default is 1 (equivalent to a distributed lock).
    /// </summary>
    public int MaxCount { get; set; } = 1;

    /// <summary>
    /// Gets or sets the interval between heartbeat updates.
    /// Default is 10 seconds.
    /// </summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets or sets the timeout after which a slot is considered expired if no heartbeat is received.
    /// Default is 30 seconds.
    /// </summary>
    public TimeSpan HeartbeatTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets the interval between acquisition attempts when waiting for a slot.
    /// Default is 5 seconds.
    /// </summary>
    public TimeSpan AcquisitionInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets or sets the maximum number of retry attempts for transient failures.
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
    /// Gets or sets optional metadata to associate with this holder.
    /// </summary>
    public Dictionary<string, string> Metadata { get; set; } = new();

    /// <summary>
    /// Gets or sets a value indicating whether the service acquires a slot by itself.
    /// Default is true.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When true, the service acquires a slot when it starts and holds it while it runs. It also
    /// acquires a slot again after the slot is released or lost. Use this to let a limited number
    /// of instances do a type of work.
    /// </para>
    /// <para>
    /// When false, the service acquires a slot only when the caller asks for one with
    /// <c>TryAcquireAsync</c>, <c>AcquireScopeAsync</c> or <c>WaitForSlotAsync</c>. After the slot is
    /// released or lost, the service does not acquire it again by itself. Use this for
    /// "acquire, do the work, release", for example a distributed lock.
    /// </para>
    /// </remarks>
    public bool AutoStart { get; set; } = true;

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
        // Reuse the shared validators so options validation stays consistent with the per-call
        // validation performed by every provider (character rules, length limits, metadata bounds).
        ParameterValidation.ValidateSemaphoreName(SemaphoreName, nameof(SemaphoreName));
        ParameterValidation.ValidateMaxCount(MaxCount, nameof(MaxCount));

        if (HolderId != null)
            ParameterValidation.ValidateHolderId(HolderId, nameof(HolderId));

        ParameterValidation.ValidateMetadata(Metadata, nameof(Metadata));

        if (HeartbeatInterval <= TimeSpan.Zero)
            throw new ArgumentException("Heartbeat interval must be positive.", nameof(HeartbeatInterval));

        if (HeartbeatTimeout <= TimeSpan.Zero)
            throw new ArgumentException("Heartbeat timeout must be positive.", nameof(HeartbeatTimeout));

        if (HeartbeatTimeout <= HeartbeatInterval)
            throw new ArgumentException("Heartbeat timeout must be greater than heartbeat interval.", nameof(HeartbeatTimeout));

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

