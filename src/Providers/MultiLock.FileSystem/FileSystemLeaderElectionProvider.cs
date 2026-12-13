using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiLock.Exceptions;

namespace MultiLock.FileSystem;

/// <summary>
/// File System implementation of the leader election provider.
/// Uses file locking to coordinate leadership across processes on the same machine.
/// </summary>
/// <remarks>
/// <para>
/// Each election group has three files in the directory: the leader file, a lock file
/// (<c>.lock</c> added to the leader file name) and, for a short time during a write, a temporary
/// file (<c>.tmp</c> added to the leader file name).
/// </para>
/// <para>
/// Every operation that changes the leader file (acquire, heartbeat, release) holds an exclusive
/// handle on the lock file while it reads the leader file, decides, and writes. This makes the
/// sequence exclusive between processes and between provider instances in one process. The
/// exclusive handle depends on the file locking of the operating system: do not set
/// <c>DOTNET_SYSTEM_IO_DISABLEFILELOCKING</c>, and do not use a file system that ignores file
/// locks (some network file systems).
/// </para>
/// </remarks>
public sealed class FileSystemLeaderElectionProvider : ILeaderElectionProvider
{
    // The retry delays and the operation-lock deadline below wait for the file system, not for lease time,
    // so they use real time and not the injected TimeProvider. A fake clock in a test must not stall file I/O.

    // How long to keep trying to delete a locked leader file on release: 10 attempts, 25 ms apart.
    private const int DeleteAttempts = 10;
    private static readonly TimeSpan DeleteRetryDelay = TimeSpan.FromMilliseconds(25);

    // How long to keep trying to move the temporary file over the leader file: 10 attempts, 25 ms apart.
    private const int MoveAttempts = 10;
    private static readonly TimeSpan MoveRetryDelay = TimeSpan.FromMilliseconds(25);

    private static readonly TimeSpan OperationLockRetryDelay = TimeSpan.FromMilliseconds(5);

    // How long to keep trying to open a leader file that Windows is deleting: 20 attempts, 5 ms apart.
    private const int ReadAttempts = 20;
    private static readonly TimeSpan ReadRetryDelay = TimeSpan.FromMilliseconds(5);

    private const string LockFileSuffix = ".lock";
    private const string TempFileSuffix = ".tmp";

    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };

    private readonly FileSystemLeaderElectionOptions options;
    private readonly ILogger<FileSystemLeaderElectionProvider> logger;
    private readonly TimeProvider timeProvider;
    private readonly SemaphoreSlim initializationLock = new(1, 1);
    private volatile bool isInitialized;
    private volatile bool isDisposed;

    /// <summary>
    /// Deletes a file. Tests replace it to make the delete fail, which on Linux does not happen
    /// when another process has the file open.
    /// </summary>
    internal Action<string> DeleteFile { get; set; } = File.Delete;

    /// <summary>
    /// Moves the temporary file over the leader file. Tests replace it to make the move fail,
    /// which on Linux does not happen when another process has the leader file open.
    /// </summary>
    internal Action<string, string> MoveFile { get; set; } = ReplaceFile;

    /// <summary>
    /// Opens the leader file for reading. Tests replace it to make the open fail as it does on
    /// Windows while a deleted file is still open in another process.
    /// </summary>
    internal Func<string, FileStream> OpenLeaderFile { get; set; } = OpenLeaderFileForRead;

    /// <summary>
    /// How long an operation waits for the operation lock. The lock is held only for one read and
    /// one write, so the wait is short. The timeout stops a wait without end if a process holds
    /// the lock and does not continue. Tests make it shorter.
    /// </summary>
    internal TimeSpan OperationLockTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Initializes a new instance of the <see cref="FileSystemLeaderElectionProvider"/> class.
    /// </summary>
    /// <param name="options">The file system options.</param>
    /// <param name="logger">The logger.</param>
    /// <remarks>The provider uses the system clock (<see cref="TimeProvider.System"/>).</remarks>
    public FileSystemLeaderElectionProvider(
        IOptions<FileSystemLeaderElectionOptions> options,
        ILogger<FileSystemLeaderElectionProvider> logger)
        : this(options, logger, TimeProvider.System)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="FileSystemLeaderElectionProvider"/> class that uses the given clock.
    /// </summary>
    /// <param name="options">The provider options.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="timeProvider">
    /// The clock for lease timestamps and expiry. Give the service the same clock, so that the service and the
    /// provider agree on when a lease expires. The dependency injection methods do this.
    /// </param>
    [ActivatorUtilitiesConstructor]
    public FileSystemLeaderElectionProvider(
        IOptions<FileSystemLeaderElectionOptions> options,
        ILogger<FileSystemLeaderElectionProvider> logger,
        TimeProvider timeProvider)
    {
        this.options = options.Value;
        this.logger = logger;
        this.timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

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
            // First look without the operation lock. Participants that are not the leader do this
            // on every election tick, and most of the time another leader is alive. They must not
            // slow down the leader, which needs the operation lock to send its heartbeat.
            LeaderFileContent? existingLeader = await ReadLeaderFileForAcquireAsync(filePath, electionGroup, cancellationToken);
            if (IsHeldByAnother(existingLeader, participantId, timeProvider.GetUtcNow().Subtract(lockTimeout)))
            {
                logger.LogDebug("Leadership acquisition failed for participant {ParticipantId} in group {ElectionGroup}. Current leader: {CurrentLeader}",
                    participantId, electionGroup, existingLeader!.LeaderId);
                return false;
            }

            // The leadership looks free. Take the operation lock, and then read again: the
            // decision and the write must be one step that no other participant can come between.
            await using FileStream operationLock = await AcquireOperationLockAsync(filePath, cancellationToken);

            DateTimeOffset now = timeProvider.GetUtcNow();
            existingLeader = await ReadLeaderFileForAcquireAsync(filePath, electionGroup, cancellationToken);
            if (IsHeldByAnother(existingLeader, participantId, now.Subtract(lockTimeout)))
            {
                logger.LogDebug("Leadership acquisition failed for participant {ParticipantId} in group {ElectionGroup}. Current leader: {CurrentLeader}",
                    participantId, electionGroup, existingLeader!.LeaderId);
                return false;
            }

            var leaderContent = new LeaderFileContent
            {
                LeaderId = participantId,
                LeadershipAcquiredAt = now,
                LastHeartbeat = now,
                Metadata = new Dictionary<string, string>(metadata)
            };

            await WriteLeaderFileAsync(filePath, leaderContent, cancellationToken);

            logger.LogInformation("Successfully acquired leadership for participant {ParticipantId} in group {ElectionGroup}",
                participantId, electionGroup);

            return true;
        }
        catch (IOException ex)
        {
            // The leader file or the temporary file could not be read or written at this moment.
            // The participant did not become leader, and tries again on the next election tick.
            logger.LogDebug(ex, "Could not acquire leadership for participant {ParticipantId} in group {ElectionGroup} - a file is in use",
                participantId, electionGroup);
            return false;
        }
        catch (TimeoutException ex)
        {
            logger.LogWarning(ex, "Could not acquire leadership for participant {ParticipantId} in group {ElectionGroup} - the operation lock was not free in time",
                participantId, electionGroup);
            return false;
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
            // No leader file means that there is nothing to release. This check also makes sure
            // that the directory exists before the lock file is opened in it.
            if (!File.Exists(filePath))
                return;

            // The check and the delete must be one step. Without the operation lock, another
            // participant can take the leadership between them, and this participant then
            // deletes the file of the new leader.
            await using FileStream operationLock = await AcquireOperationLockAsync(filePath, cancellationToken);

            LeaderFileContent? leader = await ReadLeaderFileAsync(filePath, cancellationToken);
            if (leader == null)
                return;

            if (leader.LeaderId == participantId)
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
            if (!File.Exists(filePath))
                return false;

            // The check and the write must be one step. Without the operation lock, a participant
            // that lost the leadership after its check writes its heartbeat over the file of the
            // new leader, and there are two leaders.
            await using FileStream operationLock = await AcquireOperationLockAsync(filePath, cancellationToken);

            LeaderFileContent? leader = await ReadLeaderFileAsync(filePath, cancellationToken);

            if (leader?.LeaderId != participantId)
                return false;

            // Update heartbeat
            leader.LastHeartbeat = timeProvider.GetUtcNow();
            leader.Metadata = new Dictionary<string, string>(metadata);

            await WriteLeaderFileAsync(filePath, leader, cancellationToken);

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
            LeaderFileContent? leader = await ReadLeaderFileAsync(filePath, cancellationToken);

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
            LeaderFileContent? leader = await ReadLeaderFileAsync(filePath, cancellationToken);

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
    /// Tells if a participant other than <paramref name="participantId"/> holds a leadership that
    /// has not expired.
    /// </summary>
    private static bool IsHeldByAnother(LeaderFileContent? leader, string participantId, DateTimeOffset expiryTime) =>
        leader != null &&
        leader.LastHeartbeat >= expiryTime &&
        leader.LeaderId != participantId;

    /// <summary>
    /// Takes the operation lock of an election group: an exclusive handle on a lock file next to
    /// the leader file. Only one participant at a time, in this process or in another, can hold
    /// it. Dispose the returned stream to release the lock.
    /// </summary>
    /// <remarks>
    /// The lock is the open handle, not the file. The operating system closes the handle when a
    /// process stops, so a process that crashes cannot leave the lock taken. The lock file itself
    /// stays in the directory and is never deleted: on Linux, to delete a lock file that another
    /// process has open lets two processes hold "the" lock on two different files.
    /// </remarks>
    /// <exception cref="TimeoutException">The lock was not free within <see cref="OperationLockTimeout"/>.</exception>
    private async Task<FileStream> AcquireOperationLockAsync(string leaderFilePath, CancellationToken cancellationToken)
    {
        string lockFilePath = leaderFilePath + LockFileSuffix;
        long deadline = Environment.TickCount64 + (long)OperationLockTimeout.TotalMilliseconds;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                // FileShare.None is exclusive on Windows (share mode) and on Linux (.NET takes an
                // exclusive advisory lock with flock, and all participants use this same call).
                return new FileStream(lockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1);
            }
            catch (IOException ex) when (ex is DirectoryNotFoundException or FileNotFoundException or PathTooLongException)
            {
                // Not a sign that another participant holds the lock. To wait does not help.
                throw;
            }
            catch (IOException ex) when (Environment.TickCount64 >= deadline)
            {
                throw new TimeoutException($"Could not take the operation lock '{lockFilePath}' within {OperationLockTimeout.TotalSeconds:0} seconds.", ex);
            }
            catch (IOException)
            {
                // Another participant holds the lock. It holds it only for one read and one write.
                await Task.Delay(OperationLockRetryDelay, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Writes the leader file so that a reader sees the full old content or the full new content,
    /// and never a part of a document. The caller must hold the operation lock.
    /// </summary>
    private async Task WriteLeaderFileAsync(string filePath, LeaderFileContent content, CancellationToken cancellationToken)
    {
        string json = JsonSerializer.Serialize(content, SerializerOptions);

        // Write a temporary file in the same directory and then move it over the leader file. The
        // move replaces the file in one step. One temporary file name for each group is enough,
        // because only the holder of the operation lock writes. A temporary file that a crashed
        // process left is overwritten here.
        string tempFilePath = filePath + TempFileSuffix;
        await File.WriteAllTextAsync(tempFilePath, json, cancellationToken);

        for (int attempt = 1; ; attempt++)
        {
            try
            {
                MoveFile(tempFilePath, filePath);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < MoveAttempts)
            {
                // On Windows the move fails while another program (a virus scanner, a backup tool,
                // a reader that does not share the file for deletion) has one of the files open.
                await Task.Delay(MoveRetryDelay, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Reads the leader file for an acquisition attempt. A file that cannot be parsed counts as
    /// no leader, so that a damaged file does not block the election for all time.
    /// </summary>
    private async Task<LeaderFileContent?> ReadLeaderFileForAcquireAsync(string filePath, string electionGroup, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadLeaderFileAsync(filePath, cancellationToken);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Error reading existing leader file for group {ElectionGroup}", electionGroup);
            return null;
        }
    }

    /// <summary>
    /// Reads and parses the leader file. The file is opened so that other processes can still
    /// replace it and delete it while it is being read.
    /// </summary>
    /// <returns>The content, or <c>null</c> if there is no leader file.</returns>
    private async Task<LeaderFileContent?> ReadLeaderFileAsync(string filePath, CancellationToken cancellationToken)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await using FileStream fileStream = OpenLeaderFile(filePath);
                using var reader = new StreamReader(fileStream);
                string content = await reader.ReadToEndAsync(cancellationToken);
                return JsonSerializer.Deserialize<LeaderFileContent>(content);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // No leader, or the leader released between two calls.
                return null;
            }
            catch (UnauthorizedAccessException) when (attempt < ReadAttempts)
            {
                // On Windows, a file that was deleted while another handle had it open stays in
                // the directory until that handle closes, and cannot be opened during that time.
                // The file is gone a moment later.
                await Task.Delay(ReadRetryDelay, cancellationToken);
            }
        }
    }

    private static FileStream OpenLeaderFileForRead(string filePath) =>
        // FileShare.Delete lets the leader replace the file (heartbeat) and delete it (release)
        // while another participant reads it. Without it, on Windows these operations fail
        // whenever another participant is reading the file.
        new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static void ReplaceFile(string tempFilePath, string filePath)
    {
        // On Windows, File.Move cannot replace a file that another participant has open for
        // reading, and participants read the leader file all the time.
        if (OperatingSystem.IsWindows() && WindowsFileReplace.TryReplace(tempFilePath, filePath))
            return;

        File.Move(tempFilePath, filePath, overwrite: true);
    }
}
