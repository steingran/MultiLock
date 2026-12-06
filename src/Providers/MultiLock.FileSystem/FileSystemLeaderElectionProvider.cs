using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiLock.Exceptions;

namespace MultiLock.FileSystem;

/// <summary>
/// File System implementation of the leader election provider.
/// Uses file locking to coordinate leadership across processes on the same machine.
/// </summary>
public sealed class FileSystemLeaderElectionProvider : ILeaderElectionProvider
{
    // How long to keep trying to delete a locked leader file on release: 10 attempts, 25 ms apart.
    private const int DeleteAttempts = 10;
    private static readonly TimeSpan DeleteRetryDelay = TimeSpan.FromMilliseconds(25);

    // How long to wait before trying again to take the election group's lock file.
    private static readonly TimeSpan GroupLockRetryDelay = TimeSpan.FromMilliseconds(10);

    private readonly FileSystemLeaderElectionOptions options;
    private readonly ILogger<FileSystemLeaderElectionProvider> logger;
    private readonly SemaphoreSlim initializationLock = new(1, 1);
    private volatile bool isInitialized;
    private volatile bool isDisposed;

    /// <summary>
    /// Deletes a file. Tests replace it to make the delete fail, which on Linux does not happen
    /// when another process has the file open.
    /// </summary>
    internal Action<string> DeleteFile { get; set; } = File.Delete;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileSystemLeaderElectionProvider"/> class.
    /// </summary>
    /// <param name="options">The file system options.</param>
    /// <param name="logger">The logger.</param>
    public FileSystemLeaderElectionProvider(
        IOptions<FileSystemLeaderElectionOptions> options,
        ILogger<FileSystemLeaderElectionProvider> logger)
    {
        this.options = options.Value;
        this.logger = logger;

        this.options.Validate();
    }

    /// <inheritdoc />
    public async Task<bool> TryAcquireLeadershipAsync(
        string electionGroup,
        string participantId,
        IReadOnlyDictionary<string, string> metadata,
        TimeSpan lockTimeout,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateElectionGroup(electionGroup);
        ParameterValidation.ValidateParticipantId(participantId);
        ParameterValidation.ValidateMetadata(metadata);
        ParameterValidation.ValidateLockTimeout(lockTimeout);
        await EnsureInitializedAsync(cancellationToken);

        string filePath = GetLeaderFilePath(electionGroup);
        EnsureDirectoryExists();

        try
        {
            // Hold the group lock while reading, checking and writing the leader file. Without it, two
            // participants can both find no valid leader and both write the file, and both then think
            // they are the leader until the next heartbeat of the one whose write was overwritten.
            await using FileStream groupLock = await AcquireGroupLockAsync(filePath, cancellationToken);

            DateTimeOffset now = DateTimeOffset.UtcNow;
            DateTimeOffset expiryTime = now.Subtract(lockTimeout);

            // Check if there's an existing leader file
            if (File.Exists(filePath))
            {
                try
                {
                    string existingContent = await ReadLeaderFileAsync(filePath, cancellationToken);
                    LeaderFileContent? existingLeader = JsonSerializer.Deserialize<LeaderFileContent>(existingContent);

                    if (existingLeader != null &&
                        existingLeader.LastHeartbeat >= expiryTime &&
                        existingLeader.LeaderId != participantId)
                    {
                        logger.LogDebug("Leadership acquisition failed for participant {ParticipantId} in group {ElectionGroup}. Current leader: {CurrentLeader}",
                            participantId, electionGroup, existingLeader.LeaderId);
                        return false;
                    }
                }
                catch (IOException ex)
                {
                    logger.LogDebug(ex, "Could not read leader file for group {ElectionGroup} - file may be locked by current leader", electionGroup);
                    // File is locked by another process (current leader), so we cannot acquire leadership
                    return false;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Error reading existing leader file for group {ElectionGroup}", electionGroup);
                    // Continue with acquisition attempt for other errors
                }
            }

            // Try to acquire leadership by creating/updating the file
            var leaderContent = new LeaderFileContent
            {
                LeaderId = participantId,
                LeadershipAcquiredAt = now,
                LastHeartbeat = now,
                Metadata = new Dictionary<string, string>(metadata)
            };

            string json = JsonSerializer.Serialize(leaderContent, new JsonSerializerOptions { WriteIndented = true });

            try
            {
                // Use FileShare.Read to allow other processes to read while we hold the lock
                // This prevents read errors while still maintaining exclusive write access
                await using var fileStream = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.Read);
                await using var writer = new StreamWriter(fileStream);
                await writer.WriteAsync(json);
                await writer.FlushAsync(cancellationToken);

                logger.LogInformation("Successfully acquired leadership for participant {ParticipantId} in group {ElectionGroup}",
                    participantId, electionGroup);

                return true;
            }
            catch (IOException ex)
            {
                // File is locked by another process (current leader), so we cannot acquire leadership
                logger.LogDebug(ex, "Could not acquire leadership for participant {ParticipantId} in group {ElectionGroup} - file is locked by current leader",
                    participantId, electionGroup);
                return false;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error acquiring leadership for participant {ParticipantId} in group {ElectionGroup}",
                participantId, electionGroup);
            throw new LeaderElectionProviderException("Failed to acquire leadership", ex);
        }
    }

    /// <inheritdoc />
    public async Task ReleaseLeadershipAsync(
        string electionGroup,
        string participantId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateElectionGroup(electionGroup);
        ParameterValidation.ValidateParticipantId(participantId);
        await EnsureInitializedAsync(cancellationToken);

        string filePath = GetLeaderFilePath(electionGroup);

        try
        {
            if (File.Exists(filePath))
            {
                // Hold the group lock, so that another participant cannot take over between the check
                // below and the delete, which would then delete the new leader's file.
                await using FileStream groupLock = await AcquireGroupLockAsync(filePath, cancellationToken);

                if (!File.Exists(filePath))
                    return;

                // Verify we are the current leader before deleting
                string content = await ReadLeaderFileAsync(filePath, cancellationToken);
                LeaderFileContent? leader = JsonSerializer.Deserialize<LeaderFileContent>(content);

                if (leader?.LeaderId == participantId)
                {
                    if (await TryDeleteLeaderFileAsync(filePath, cancellationToken))
                    {
                        logger.LogInformation("Released leadership for participant {ParticipantId} in group {ElectionGroup}",
                            participantId, electionGroup);
                    }
                    else
                    {
                        // The file stays, so other participants can take over only when the lock times out.
                        logger.LogWarning("Could not delete leader file for participant {ParticipantId} in group {ElectionGroup} - file is locked. " +
                            "Other participants can take over when the lock times out",
                            participantId, electionGroup);
                    }
                }
                else
                {
                    logger.LogWarning("Cannot release leadership for participant {ParticipantId} in group {ElectionGroup} - not the current leader",
                        participantId, electionGroup);
                }
            }
        }
        catch (IOException ex)
        {
            // File is locked - log as debug since this is expected during concurrent operations
            logger.LogDebug(ex, "Could not read leader file for participant {ParticipantId} in group {ElectionGroup} - file is locked",
                participantId, electionGroup);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error releasing leadership for participant {ParticipantId} in group {ElectionGroup}",
                participantId, electionGroup);
            throw new LeaderElectionProviderException("Failed to release leadership", ex);
        }
    }

    /// <inheritdoc />
    public async Task<bool> UpdateHeartbeatAsync(
        string electionGroup,
        string participantId,
        IReadOnlyDictionary<string, string> metadata,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateElectionGroup(electionGroup);
        ParameterValidation.ValidateParticipantId(participantId);
        ParameterValidation.ValidateMetadata(metadata);
        await EnsureInitializedAsync(cancellationToken);

        string filePath = GetLeaderFilePath(electionGroup);
        EnsureDirectoryExists();

        try
        {
            // Hold the group lock while reading, checking and writing the leader file. Without it, the
            // leader can read the file, another participant can take over, and the leader then writes
            // its own ID back over the new leader's.
            await using FileStream groupLock = await AcquireGroupLockAsync(filePath, cancellationToken);

            if (!File.Exists(filePath))
                return false;

            string content = await ReadLeaderFileAsync(filePath, cancellationToken);
            LeaderFileContent? leader = JsonSerializer.Deserialize<LeaderFileContent>(content);

            if (leader?.LeaderId != participantId)
                return false;

            // Update heartbeat
            leader.LastHeartbeat = DateTimeOffset.UtcNow;
            leader.Metadata = new Dictionary<string, string>(metadata);

            string json = JsonSerializer.Serialize(leader, new JsonSerializerOptions { WriteIndented = true });

            // Use FileShare.Read to allow other processes to read while we hold the lock
            await using var fileStream = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.Read);
            await using var writer = new StreamWriter(fileStream);
            await writer.WriteAsync(json);
            await writer.FlushAsync(cancellationToken);

            logger.LogDebug("Updated heartbeat for leader {ParticipantId} in group {ElectionGroup}",
                participantId, electionGroup);

            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error updating heartbeat for participant {ParticipantId} in group {ElectionGroup}",
                participantId, electionGroup);
            throw new LeaderElectionProviderException("Failed to update heartbeat", ex);
        }
    }

    /// <inheritdoc />
    public async Task<LeaderInfo?> GetCurrentLeaderAsync(
        string electionGroup,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateElectionGroup(electionGroup);
        await EnsureInitializedAsync(cancellationToken);

        string filePath = GetLeaderFilePath(electionGroup);

        try
        {
            if (!File.Exists(filePath))
                return null;

            string content = await ReadLeaderFileAsync(filePath, cancellationToken);
            LeaderFileContent? leader = JsonSerializer.Deserialize<LeaderFileContent>(content);

            if (leader == null)
                return null;

            return new LeaderInfo(
                leader.LeaderId,
                leader.LeadershipAcquiredAt,
                leader.LastHeartbeat,
                leader.Metadata);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error getting current leader for group {ElectionGroup}", electionGroup);
            throw new LeaderElectionProviderException("Failed to get current leader", ex);
        }
    }

    /// <inheritdoc />
    public async Task<bool> IsLeaderAsync(
        string electionGroup,
        string participantId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateElectionGroup(electionGroup);
        ParameterValidation.ValidateParticipantId(participantId);
        await EnsureInitializedAsync(cancellationToken);

        string filePath = GetLeaderFilePath(electionGroup);

        try
        {
            if (!File.Exists(filePath))
                return false;

            string content = await ReadLeaderFileAsync(filePath, cancellationToken);
            LeaderFileContent? leader = JsonSerializer.Deserialize<LeaderFileContent>(content);

            return leader?.LeaderId == participantId;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error checking leadership for participant {ParticipantId} in group {ElectionGroup}",
                participantId, electionGroup);
            throw new LeaderElectionProviderException("Failed to check leadership", ex);
        }
    }

    /// <inheritdoc />
    public async Task<bool> HealthCheckAsync(CancellationToken cancellationToken = default)
    {
        if (isDisposed)
            return false;

        try
        {
            await EnsureInitializedAsync(cancellationToken);
            return Directory.Exists(options.DirectoryPath);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Health check failed for File System provider");
            return false;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (isDisposed) return;
        isDisposed = true;
        initializationLock.Dispose();
    }

    private void ThrowIfDisposed()
    {
        if (!isDisposed) return;
        throw new ObjectDisposedException(nameof(FileSystemLeaderElectionProvider));
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (isInitialized)
            return;

        await initializationLock.WaitAsync(cancellationToken);
        try
        {
            if (isInitialized)
                return;

            if (options.AutoCreateDirectory && !Directory.Exists(options.DirectoryPath))
            {
                Directory.CreateDirectory(options.DirectoryPath);
                logger.LogInformation("Created leader election directory: {DirectoryPath}", options.DirectoryPath);
            }

            isInitialized = true;
        }
        finally
        {
            initializationLock.Release();
        }
    }

    private string GetLeaderFilePath(string electionGroup)
    {
        string fileName = $"{electionGroup}{options.FileExtension}";
        return Path.Combine(options.DirectoryPath, fileName);
    }

    /// <summary>
    /// Takes the lock for the election group that <paramref name="leaderFilePath"/> belongs to. The lock is
    /// a file next to the leader file, opened with <see cref="FileShare.None"/>. The operating system lets
    /// only one handle hold it, across threads and processes, and releases it when the returned stream
    /// is disposed or the process ends. Tries again until the lock is free or the operation is cancelled.
    /// </summary>
    private static async Task<FileStream> AcquireGroupLockAsync(string leaderFilePath, CancellationToken cancellationToken)
    {
        string lockFilePath = leaderFilePath + ".lock";
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(lockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when (ex is not DirectoryNotFoundException and not PathTooLongException)
            {
                // Another participant holds the lock.
                await Task.Delay(GroupLockRetryDelay, cancellationToken);
            }
        }
    }

    private void EnsureDirectoryExists()
    {
        if (!Directory.Exists(options.DirectoryPath))
        {
            Directory.CreateDirectory(options.DirectoryPath);
            logger.LogDebug("Created leader election directory: {DirectoryPath}", options.DirectoryPath);
        }
    }

    /// <summary>
    /// Deletes the leader file. Retries for a short time if another process has the file open in a
    /// way that does not allow deletion.
    /// </summary>
    /// <returns><c>true</c> if the file was deleted; <c>false</c> if it was still locked after the last attempt.</returns>
    private async Task<bool> TryDeleteLeaderFileAsync(string filePath, CancellationToken cancellationToken)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                DeleteFile(filePath);
                return true;
            }
            catch (IOException) when (attempt < DeleteAttempts)
            {
                await Task.Delay(DeleteRetryDelay, cancellationToken);
            }
            catch (IOException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Reads the leader file content. The file is opened so that other processes can still write it
    /// and delete it while it is being read.
    /// </summary>
    private static async Task<string> ReadLeaderFileAsync(string filePath, CancellationToken cancellationToken)
    {
        // FileShare.ReadWrite allows reading even when another process has the file open for writing.
        // This is necessary on Linux where file locking is more strict.
        // FileShare.Delete lets the leader delete the file while another participant reads it. Without
        // it, on Windows the release fails whenever another participant is reading the file, and the
        // others must wait for the lock to time out.
        await using var fileStream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fileStream);
        return await reader.ReadToEndAsync(cancellationToken);
    }
}
