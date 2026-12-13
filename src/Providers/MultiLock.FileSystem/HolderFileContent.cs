namespace MultiLock.FileSystem;

/// <summary>
/// Represents the content of a semaphore holder file.
/// </summary>
internal sealed class HolderFileContent
{
    /// <summary>
    /// Gets or sets the holder identifier.
    /// </summary>
    public string HolderId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the timestamp when the slot was acquired.
    /// </summary>
    public DateTimeOffset AcquiredAt { get; set; }

    /// <summary>
    /// Gets or sets the timestamp of the last heartbeat.
    /// </summary>
    public DateTimeOffset LastHeartbeat { get; set; }

    /// <summary>
    /// Gets or sets the metadata associated with this holder.
    /// </summary>
    public Dictionary<string, string> Metadata { get; set; } = new();

    /// <summary>
    /// Gets or sets the fencing token of the slot. Null in a file that an earlier version of this
    /// library wrote, or when the token counter could not be read.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? FencingToken { get; set; }

    /// <summary>
    /// Gets or sets the slot timeout that the holder gave when it acquired or renewed the slot. The
    /// cleanup of names that are not used any more uses it to find expired holders. Null in a file
    /// that an earlier version of this library wrote.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TimeSpan? SlotTimeout { get; set; }
}
