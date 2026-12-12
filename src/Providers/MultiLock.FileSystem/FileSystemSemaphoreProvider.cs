using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiLock.Exceptions;

namespace MultiLock.FileSystem;

/// <summary>
/// File System implementation of the semaphore provider.
/// Uses files in a directory to track semaphore holders.
/// </summary>
/// <remarks>
/// Fencing tokens come from a counter file (<c>.fencing-token</c>) in the directory of the
/// semaphore. The provider reads and writes the file while it holds the lock file of the
/// semaphore, and it replaces the file atomically. The file stays when the semaphore has no
/// holders. Do not delete it: without the file the tokens start again at 1. If the file cannot be
/// read, the provider continues to work and the token is <see langword="null"/>.
/// </remarks>
public sealed class FileSystemSemaphoreProvider : IFencingTokenSemaphoreProvider
{
    internal const string LockFileName = ".lock";
    internal const string FencingTokenFileName = ".fencing-token";

    private readonly FileSystemSemaphoreOptions options;
    private readonly ILogger<FileSystemSemaphoreProvider> logger;
    private readonly TimeProvider timeProvider;
    private readonly SemaphoreSlim initializationLock = new(1, 1);
    private readonly object fileLock = new();
    private volatile bool isInitialized;
    private volatile bool isDisposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileSystemSemaphoreProvider"/> class.
    /// </summary>
    /// <param name="options">The file system options.</param>
    /// <param name="logger">The logger.</param>
    /// <remarks>The provider uses the system clock (<see cref="TimeProvider.System"/>).</remarks>
    public FileSystemSemaphoreProvider(
        IOptions<FileSystemSemaphoreOptions> options,
        ILogger<FileSystemSemaphoreProvider> logger)
        : this(options, logger, TimeProvider.System)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="FileSystemSemaphoreProvider"/> class that uses the given clock.
    /// </summary>
    /// <param name="options">The provider options.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="timeProvider">
    /// The clock for lease timestamps and expiry. Give the service the same clock, so that the service and the
    /// provider agree on when a lease expires. The dependency injection methods do this.
    /// </param>
    [ActivatorUtilitiesConstructor]
    public FileSystemSemaphoreProvider(
        IOptions<FileSystemSemaphoreOptions> options,
        ILogger<FileSystemSemaphoreProvider> logger,
        TimeProvider timeProvider)
    {
        this.options = options.Value;
        this.logger = logger;
        this.timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

        this.options.Validate();
    }

    /// <inheritdoc />
    public async Task<bool> TryAcquireAsync(
        string semaphoreName,
        string holderId,
        int maxCount,
        IReadOnlyDictionary<string, string> metadata,
        TimeSpan slotTimeout,
        CancellationToken cancellationToken = default)
    {
        SemaphoreAcquireResult result = await TryAcquireWithFencingTokenAsync(
            semaphoreName, holderId, maxCount, metadata, slotTimeout, cancellationToken);
        return result.Acquired;
    }

    /// <inheritdoc />
    public async Task<SemaphoreAcquireResult> TryAcquireWithFencingTokenAsync(
        string semaphoreName,
        string holderId,
        int maxCount,
        IReadOnlyDictionary<string, string> metadata,
        TimeSpan slotTimeout,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateSemaphoreName(semaphoreName);
        ParameterValidation.ValidateHolderId(holderId);
        ParameterValidation.ValidateMaxCount(maxCount);
        ParameterValidation.ValidateMetadata(metadata);
        ParameterValidation.ValidateSlotTimeout(slotTimeout);
        await EnsureInitializedAsync(cancellationToken);

        try
        {
            string semaphoreDir = GetSemaphoreDirectory(semaphoreName);
            EnsureDirectoryExists(semaphoreDir);

            // Use a per-semaphore OS lock file so that the count-then-create operation is
            // atomic across processes (not just across threads). lock(fileLock) alone is a
            // C# monitor and has no cross-process effect. The lock file is held open with
            // FileShare.None for the duration of the critical section; closing/disposing the
            // FileStream releases the OS lock automatically.
            string lockFilePath = Path.Combine(semaphoreDir, LockFileName);
            await using FileStream lockFile = await AcquireLockFileAsync(lockFilePath, cancellationToken);

            DateTimeOffset now = timeProvider.GetUtcNow();
            DateTimeOffset expiryTime = now.Subtract(slotTimeout);

            // Clean up expired holders
            CleanupExpiredHolders(semaphoreDir, expiryTime);

            // Check if holder already exists (renewal)
            string holderFilePath = GetHolderFilePath(semaphoreDir, holderId);
            if (File.Exists(holderFilePath))
            {
                HolderFileContent? existingHolder = ReadHolderFile(holderFilePath);
                if (existingHolder != null)
                {
                    existingHolder.LastHeartbeat = now;
                    existingHolder.Metadata = new Dictionary<string, string>(metadata);
                    WriteHolderFile(holderFilePath, existingHolder);
                    logger.LogInformation("Renewed slot for holder {HolderId} in semaphore {SemaphoreName}",
                        holderId, semaphoreName);
                    // A renewal keeps the token of the slot.
                    return SemaphoreAcquireResult.Success(existingHolder.FencingToken);
                }
            }

            // Count only valid, non-expired holders; corrupt or unreadable files must not
            // consume capacity since CleanupExpiredHolders leaves them in place.
            int currentCount = CountActiveHolders(semaphoreDir, expiryTime);
            if (currentCount >= maxCount)
            {
                logger.LogDebug("Failed to acquire slot for holder {HolderId} in semaphore {SemaphoreName} - full ({CurrentCount}/{MaxCount})",
                    holderId, semaphoreName, currentCount, maxCount);
                return SemaphoreAcquireResult.NotAcquired;
            }

            // Take the next fencing token before the holder file is written. If the process stops
            // between the two writes, one token is not used, and that is safe.
            long? fencingToken = TakeNextFencingToken(semaphoreDir, semaphoreName);

            // Create new holder file
            var holderContent = new HolderFileContent
            {
                HolderId = holderId,
                AcquiredAt = now,
                LastHeartbeat = now,
                Metadata = new Dictionary<string, string>(metadata),
                FencingToken = fencingToken
            };

            WriteHolderFile(holderFilePath, holderContent);
            logger.LogInformation("Acquired slot for holder {HolderId} in semaphore {SemaphoreName}",
                holderId, semaphoreName);
            return SemaphoreAcquireResult.Success(fencingToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error acquiring slot for holder {HolderId} in semaphore {SemaphoreName}",
                holderId, semaphoreName);
            throw new SemaphoreProviderException("Failed to acquire semaphore slot", ex);
        }
    }

    // Polls until the per-semaphore OS lock file can be opened exclusively (FileShare.None).
    // This provides cross-process mutual exclusion for the count-and-acquire critical section.
    // The retry delay waits for the file system, not for lease time, so it uses real time and not the
    // injected TimeProvider. A fake clock in a test must not stall file I/O.
    private static async Task<FileStream> AcquireLockFileAsync(string lockFilePath, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(lockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                await Task.Delay(10, cancellationToken);
            }
        }
    }

    /// <inheritdoc />
    public async Task ReleaseAsync(
        string semaphoreName,
        string holderId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateSemaphoreName(semaphoreName);
        ParameterValidation.ValidateHolderId(holderId);
        await EnsureInitializedAsync(cancellationToken);

        try
        {
            string semaphoreDir = GetSemaphoreDirectory(semaphoreName);

            // If the directory doesn't exist there is nothing to release.
            if (!Directory.Exists(semaphoreDir))
            {
                logger.LogDebug("Holder {HolderId} not found in semaphore {SemaphoreName}", holderId, semaphoreName);
                return;
            }

            // Use the same per-semaphore OS lock file as TryAcquireAsync to prevent
            // cross-process races between concurrent Release / Heartbeat / Acquire calls.
            string lockFilePath = Path.Combine(semaphoreDir, LockFileName);
            await using FileStream lockFile = await AcquireLockFileAsync(lockFilePath, cancellationToken);

            string holderFilePath = GetHolderFilePath(semaphoreDir, holderId);
            if (File.Exists(holderFilePath))
            {
                File.Delete(holderFilePath);
                logger.LogInformation("Released slot for holder {HolderId} in semaphore {SemaphoreName}",
                    holderId, semaphoreName);
            }
            else
            {
                logger.LogDebug("Holder {HolderId} not found in semaphore {SemaphoreName}", holderId, semaphoreName);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error releasing slot for holder {HolderId} in semaphore {SemaphoreName}",
                holderId, semaphoreName);
            throw new SemaphoreProviderException("Failed to release semaphore slot", ex);
        }
    }

    /// <inheritdoc />
    public async Task<bool> UpdateHeartbeatAsync(
        string semaphoreName,
        string holderId,
        IReadOnlyDictionary<string, string> metadata,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateSemaphoreName(semaphoreName);
        ParameterValidation.ValidateHolderId(holderId);
        ParameterValidation.ValidateMetadata(metadata);
        await EnsureInitializedAsync(cancellationToken);

        try
        {
            string semaphoreDir = GetSemaphoreDirectory(semaphoreName);

            if (!Directory.Exists(semaphoreDir))
            {
                logger.LogWarning("Heartbeat update failed for holder {HolderId} in semaphore {SemaphoreName} - not a holder",
                    holderId, semaphoreName);
                return false;
            }

            // Use the same per-semaphore OS lock file as TryAcquireAsync to prevent
            // cross-process races between concurrent Heartbeat / Release / Acquire calls.
            string lockFilePath = Path.Combine(semaphoreDir, LockFileName);
            await using FileStream lockFile = await AcquireLockFileAsync(lockFilePath, cancellationToken);

            string holderFilePath = GetHolderFilePath(semaphoreDir, holderId);
            if (!File.Exists(holderFilePath))
            {
                logger.LogWarning("Heartbeat update failed for holder {HolderId} in semaphore {SemaphoreName} - not a holder",
                    holderId, semaphoreName);
                return false;
            }

            HolderFileContent? holder = ReadHolderFile(holderFilePath);
            if (holder == null)
                return false;

            holder.LastHeartbeat = timeProvider.GetUtcNow();
            holder.Metadata = new Dictionary<string, string>(metadata);
            WriteHolderFile(holderFilePath, holder);

            logger.LogDebug("Updated heartbeat for holder {HolderId} in semaphore {SemaphoreName}",
                holderId, semaphoreName);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error updating heartbeat for holder {HolderId} in semaphore {SemaphoreName}",
                holderId, semaphoreName);
            throw new SemaphoreProviderException("Failed to update heartbeat", ex);
        }
    }

    /// <inheritdoc />
    public async Task<int> GetCurrentCountAsync(
        string semaphoreName,
        TimeSpan slotTimeout,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateSemaphoreName(semaphoreName);
        await EnsureInitializedAsync(cancellationToken);

        try
        {
            lock (fileLock)
            {
                string semaphoreDir = GetSemaphoreDirectory(semaphoreName);
                if (!Directory.Exists(semaphoreDir))
                    return 0;

                DateTimeOffset expiryTime = timeProvider.GetUtcNow().Subtract(slotTimeout);
                return CountActiveHolders(semaphoreDir, expiryTime);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error getting current count for semaphore {SemaphoreName}", semaphoreName);
            throw new SemaphoreProviderException("Failed to get current count", ex);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SemaphoreHolder>> GetHoldersAsync(
        string semaphoreName,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateSemaphoreName(semaphoreName);
        await EnsureInitializedAsync(cancellationToken);

        try
        {
            lock (fileLock)
            {
                string semaphoreDir = GetSemaphoreDirectory(semaphoreName);
                if (!Directory.Exists(semaphoreDir))
                    return [];

                var holders = new List<SemaphoreHolder>();
                foreach (string filePath in GetHolderFiles(semaphoreDir))
                {
                    HolderFileContent? holder = ReadHolderFile(filePath);
                    if (holder != null)
                    {
                        holders.Add(new SemaphoreHolder(holder.HolderId, holder.AcquiredAt, holder.LastHeartbeat, holder.Metadata)
                        {
                            FencingToken = holder.FencingToken
                        });
                    }
                }
                return holders;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error getting holders for semaphore {SemaphoreName}", semaphoreName);
            throw new SemaphoreProviderException("Failed to get holders", ex);
        }
    }

    /// <inheritdoc />
    public async Task<bool> IsHoldingAsync(
        string semaphoreName,
        string holderId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateSemaphoreName(semaphoreName);
        ParameterValidation.ValidateHolderId(holderId);
        await EnsureInitializedAsync(cancellationToken);

        try
        {
            lock (fileLock)
            {
                string semaphoreDir = GetSemaphoreDirectory(semaphoreName);
                string holderFilePath = GetHolderFilePath(semaphoreDir, holderId);
                return File.Exists(holderFilePath);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error checking if holder {HolderId} is holding semaphore {SemaphoreName}",
                holderId, semaphoreName);
            throw new SemaphoreProviderException("Failed to check holding status", ex);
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
            logger.LogWarning(ex, "Health check failed for File System semaphore provider");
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
        throw new ObjectDisposedException(nameof(FileSystemSemaphoreProvider));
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
                logger.LogInformation("Created semaphore directory: {DirectoryPath}", options.DirectoryPath);
            }

            isInitialized = true;
        }
        finally
        {
            initializationLock.Release();
        }
    }

    private string GetSemaphoreDirectory(string semaphoreName)
    {
        // Normalize the base path so Path.GetFullPath comparisons are correct.
        string basePath = Path.GetFullPath(options.DirectoryPath).TrimEnd(Path.DirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        string candidatePath = Path.GetFullPath(Path.Combine(options.DirectoryPath, semaphoreName));

        // Reject paths that resolve outside the configured base directory (e.g. "..").
        if (!candidatePath.StartsWith(basePath, StringComparison.Ordinal))
            throw new ArgumentException(
                $"Semaphore name '{semaphoreName}' resolves to a path outside the configured directory.",
                nameof(semaphoreName));

        return candidatePath;
    }

    private string GetHolderFilePath(string semaphoreDir, string holderId)
    {
        string normalizedDir = semaphoreDir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string candidatePath = Path.GetFullPath(Path.Combine(semaphoreDir, $"{holderId}{options.FileExtension}"));

        if (!candidatePath.StartsWith(normalizedDir, StringComparison.Ordinal))
            throw new ArgumentException(
                $"Holder ID '{holderId}' resolves to a path outside the semaphore directory.",
                nameof(holderId));

        return candidatePath;
    }

    private static void EnsureDirectoryExists(string directoryPath)
    {
        if (!Directory.Exists(directoryPath))
            Directory.CreateDirectory(directoryPath);
    }

    private void CleanupExpiredHolders(string semaphoreDir, DateTimeOffset expiryTime)
    {
        if (!Directory.Exists(semaphoreDir))
            return;

        foreach (string filePath in GetHolderFiles(semaphoreDir))
        {
            try
            {
                HolderFileContent? holder = ReadHolderFile(filePath);
                if (holder == null)
                {
                    // Unreadable/corrupt file. Because WriteHolderFile writes atomically a holder
                    // file is never observed half-written, so a null parse means genuine corruption.
                    // Remove it during cleanup so corrupt files cannot accumulate indefinitely.
                    File.Delete(filePath);
                    logger.LogWarning("Removed corrupt holder file {FilePath}", filePath);
                }
                else if (holder.LastHeartbeat < expiryTime)
                {
                    File.Delete(filePath);
                    logger.LogDebug("Cleaned up expired holder {HolderId}", holder.HolderId);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Error cleaning up holder file {FilePath}", filePath);
            }
        }
    }

    // Returns the holder files of a semaphore. The lock file and the fencing token file are not
    // holder files, also when the configured file extension matches their names. This is
    // important for the cleanup, which deletes a holder file that it cannot parse.
    private string[] GetHolderFiles(string semaphoreDir)
    {
        return Directory.GetFiles(semaphoreDir, $"*{options.FileExtension}")
            .Where(filePath =>
            {
                string fileName = Path.GetFileName(filePath);
                return !string.Equals(fileName, LockFileName, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(fileName, FencingTokenFileName, StringComparison.OrdinalIgnoreCase);
            })
            .ToArray();
    }

    /// <summary>
    /// Increments the fencing token counter of a semaphore and returns the new value. The caller
    /// must hold the lock file of the semaphore.
    /// </summary>
    /// <returns>
    /// The new token, or null if the counter file exists but cannot be read. The file is then left
    /// as it is: the provider does not start the counter again, because a token that is not larger
    /// than an earlier token is worse than no token.
    /// </returns>
    private long? TakeNextFencingToken(string semaphoreDir, string semaphoreName)
    {
        string counterPath = Path.Combine(semaphoreDir, FencingTokenFileName);

        long lastToken = 0;
        if (File.Exists(counterPath))
        {
            string content = File.ReadAllText(counterPath).Trim();
            if (!long.TryParse(content, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out lastToken)
                || lastToken == long.MaxValue)
            {
                logger.LogError(
                    "The fencing token file {FilePath} of semaphore {SemaphoreName} does not contain a valid number. Fencing tokens are not available until the file is repaired",
                    counterPath, semaphoreName);
                return null;
            }
        }

        long nextToken = lastToken + 1;
        WriteFileAtomically(counterPath, nextToken.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return nextToken;
    }

    private int CountActiveHolders(string semaphoreDir, DateTimeOffset expiryTime)
    {
        if (!Directory.Exists(semaphoreDir))
            return 0;

        return GetHolderFiles(semaphoreDir)
            .Select(ReadHolderFile)
            .Count(holder => holder != null && holder.LastHeartbeat >= expiryTime);
    }

    private static HolderFileContent? ReadHolderFile(string filePath)
    {
        try
        {
            string content = File.ReadAllText(filePath);
            return JsonSerializer.Deserialize<HolderFileContent>(content);
        }
        catch
        {
            return null;
        }
    }

    private static void WriteHolderFile(string filePath, HolderFileContent content)
    {
        string json = JsonSerializer.Serialize(content, new JsonSerializerOptions { WriteIndented = true });
        WriteFileAtomically(filePath, json);
    }

    // On Windows the replace fails for a short time while another process has the target file
    // open, for example a virus scanner that reads the file that was written a moment ago. The
    // fencing token file is replaced on each new acquisition, so this is tried again a few times
    // before the error is passed on.
    private static void ReplaceFile(string tempPath, string filePath)
    {
        const int maxAttempts = 5;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(tempPath, filePath, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts && (ex is IOException or UnauthorizedAccessException))
            {
                Thread.Sleep(20 * attempt);
            }
        }
    }

    private static void WriteFileAtomically(string filePath, string json)
    {
        // Write atomically: serialise into a uniquely-named temp file in the same directory,
        // flush it to disk, then atomically replace the target via File.Move(overwrite: true)
        // (MoveFileEx with REPLACE_EXISTING). A crash mid-write can only ever leave behind a
        // stray ".tmp-*" file, never a half-written holder file that CountActiveHolders would
        // silently exclude — which would otherwise let the live count exceed maxCount.
        string directory = Path.GetDirectoryName(filePath)!;
        string tempPath = Path.Combine(directory, $"{Path.GetFileName(filePath)}.tmp-{Guid.NewGuid():N}");

        try
        {
            File.WriteAllText(tempPath, json);
            ReplaceFile(tempPath, filePath);
        }
        catch
        {
            // Best-effort cleanup of the temp file if the move failed; never mask the original error.
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // Ignore cleanup failures.
            }

            throw;
        }
    }
}
