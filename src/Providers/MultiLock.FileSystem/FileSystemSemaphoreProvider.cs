using System.Diagnostics;
using System.Globalization;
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
/// <para>
/// Each semaphore name has a directory with one file for each holder. The directory exists only
/// while the semaphore has holders: the provider removes it when the last holder releases its slot.
/// The directories of names whose holders all expired (for example after a process stopped) are
/// removed by a cleanup that an acquisition starts, at most once in five minutes for each provider
/// instance. The cleanup judges each holder by the slot timeout in its file.
/// </para>
/// <para>
/// The names share a fixed set of <see cref="StripeCount"/> stripes in the subdirectory
/// <c>~stripes</c>. The provider puts each name in a stripe by a hash of the name. Each stripe has a
/// lock file (<c>NNN.lock</c>) and a fencing token counter (<c>NNN.fencing-token</c>). The provider
/// holds the lock file of the stripe while it changes a name, and while it creates or removes the
/// directory of the name. The names of a stripe share the counter, so the tokens of a name increase,
/// but they are not consecutive. Do not delete the stripe files: without the counter the tokens
/// start again at 1. If a counter file cannot be read, the provider continues to work and the token
/// is <see langword="null"/>.
/// </para>
/// <para>
/// Earlier versions kept a lock file (<c>.lock</c>) and a counter file (<c>.fencing-token</c>) in
/// the directory of each name. The provider moves the value of such a counter into the stripe
/// counter before it uses a token of that name or removes the directory, so tokens continue to
/// increase after the upgrade. Do not run an earlier version and this version on the same directory
/// at the same time: they use different lock files and do not exclude each other.
/// </para>
/// </remarks>
public sealed class FileSystemSemaphoreProvider : IFencingTokenSemaphoreProvider
{
    /// <summary>The lock file in the directory of a name, from earlier versions.</summary>
    internal const string LockFileName = ".lock";

    /// <summary>The counter file in the directory of a name, from earlier versions.</summary>
    internal const string FencingTokenFileName = ".fencing-token";

    /// <summary>
    /// The directory of the stripe files. The name contains a character that a semaphore name
    /// cannot contain, so it cannot be the directory of a semaphore.
    /// </summary>
    internal const string StripeDirectoryName = "~stripes";

    /// <summary>
    /// The number of stripes. This value and <see cref="GetStripe"/> are part of the file format:
    /// all processes that use a directory must put a name in the same stripe.
    /// </summary>
    internal const int StripeCount = 256;

    private const string stripeLockExtension = ".lock";
    private const string stripeCounterExtension = ".fencing-token";
    private const int maxFileSystemAttempts = 5;

    private readonly FileSystemSemaphoreOptions options;
    private readonly ILogger<FileSystemSemaphoreProvider> logger;
    private readonly TimeProvider timeProvider;
    private readonly SemaphoreSlim initializationLock = new(1, 1);
    private readonly object fileLock = new();
    private long lastCleanupTicks;
    private int isCleaningUp;
    private string? cleanupResumeAfter;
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
        lastCleanupTicks = this.timeProvider.GetUtcNow().UtcTicks;
    }

    /// <summary>
    /// Gets or sets how often the provider looks for names whose holders all expired. The cleanup
    /// runs at the end of an acquisition when this time has passed since the last cleanup.
    /// </summary>
    internal TimeSpan ExpiredNameCleanupInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Gets or sets how long one cleanup of expired names can work (real time) before it stops and
    /// leaves the rest to the next acquisition.
    /// </summary>
    internal TimeSpan ExpiredNameCleanupBudget { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Gets or sets the method that deletes an empty name directory. Tests replace it to simulate
    /// a delete that fails, as it does on Windows while another process has a handle in the directory.
    /// </summary>
    internal Action<string> DeleteDirectory { get; set; } = path => Directory.Delete(path, recursive: false);

    /// <summary>
    /// Gets or sets the method that writes a file atomically (path, content). Tests replace it to
    /// simulate a write that fails, as it does on Windows while a removed directory is still open.
    /// </summary>
    internal Action<string, string> WriteFile { get; set; } = WriteFileAtomically;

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

        SemaphoreAcquireResult result;
        try
        {
            string semaphoreDir = GetSemaphoreDirectory(semaphoreName);
            int stripe = GetStripe(semaphoreDir);

            // The lock file of the stripe makes the count-then-create operation atomic across
            // processes (not just across threads). lock(fileLock) alone is a C# monitor and has no
            // cross-process effect. The lock file is held open with FileShare.None for the duration
            // of the critical section; disposing the FileStream releases the OS lock.
            await using (FileStream stripeLock = await AcquireStripeLockAsync(stripe, cancellationToken))
            {
                result = AcquireWhileLocked(semaphoreDir, stripe, semaphoreName, holderId, maxCount, metadata, slotTimeout);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error acquiring slot for holder {HolderId} in semaphore {SemaphoreName}",
                holderId, semaphoreName);
            throw new SemaphoreProviderException("Failed to acquire semaphore slot", ex);
        }

        // After the acquisition, so that the cleanup cannot change its result.
        await CleanUpExpiredNamesIfDueAsync();
        return result;
    }

    private SemaphoreAcquireResult AcquireWhileLocked(
        string semaphoreDir,
        int stripe,
        string semaphoreName,
        string holderId,
        int maxCount,
        IReadOnlyDictionary<string, string> metadata,
        TimeSpan slotTimeout)
    {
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
                existingHolder.SlotTimeout = slotTimeout;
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
        long? fencingToken = TakeNextFencingToken(stripe, semaphoreDir, semaphoreName);

        var holderContent = new HolderFileContent
        {
            HolderId = holderId,
            AcquiredAt = now,
            LastHeartbeat = now,
            Metadata = new Dictionary<string, string>(metadata),
            FencingToken = fencingToken,
            SlotTimeout = slotTimeout
        };

        WriteNewHolderFile(semaphoreDir, holderFilePath, holderContent);
        logger.LogInformation("Acquired slot for holder {HolderId} in semaphore {SemaphoreName}",
            holderId, semaphoreName);
        return SemaphoreAcquireResult.Success(fencingToken);
    }

    // Writes the file of a new holder, and creates the directory of the name first. On Windows a
    // directory that was removed stays for a short time while another process (for example a
    // reader of the holders) still has a handle in it, and no file can be created in it until then.
    // So the write is tried again a few times before the error is passed on.
    private void WriteNewHolderFile(string semaphoreDir, string holderFilePath, HolderFileContent content)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                Directory.CreateDirectory(semaphoreDir);
                WriteHolderFile(holderFilePath, content);
                return;
            }
            catch (Exception ex) when (attempt < maxFileSystemAttempts && (ex is IOException or UnauthorizedAccessException))
            {
                logger.LogDebug(ex, "Could not write holder file {FilePath}, attempt {Attempt}", holderFilePath, attempt);
                Thread.Sleep(20 * attempt);
            }
        }
    }

    // Polls until the lock file of a stripe can be opened exclusively (FileShare.None).
    // This provides cross-process mutual exclusion for all changes to the names of the stripe.
    // The retry delay waits for the file system, not for lease time, so it uses real time and not the
    // injected TimeProvider. A fake clock in a test must not stall file I/O.
    private async Task<FileStream> AcquireStripeLockAsync(int stripe, CancellationToken cancellationToken)
    {
        string stripeDir = GetStripeDirectory();
        string lockFilePath = Path.Combine(stripeDir, FormatStripe(stripe) + stripeLockExtension);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(lockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (DirectoryNotFoundException)
            {
                // The stripe directory does not exist yet. An error here (for example no permission)
                // is passed on, so that the loop cannot continue without an end.
                Directory.CreateDirectory(stripeDir);
            }
            catch (IOException)
            {
                // Another thread or process holds the lock.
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

            // Use the same stripe lock as TryAcquireAsync to prevent cross-process races between
            // concurrent Release / Heartbeat / Acquire calls and the removal of the directory.
            int stripe = GetStripe(semaphoreDir);
            await using FileStream stripeLock = await AcquireStripeLockAsync(stripe, cancellationToken);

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

            TryRemoveNameDirectory(semaphoreDir, stripe);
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

            // Use the same stripe lock as TryAcquireAsync to prevent cross-process races between
            // concurrent Heartbeat / Release / Acquire calls and the removal of the directory.
            await using FileStream stripeLock = await AcquireStripeLockAsync(GetStripe(semaphoreDir), cancellationToken);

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

    /// <summary>
    /// Returns the stripe of a name directory: a stable hash (FNV-1a) of the directory name in upper
    /// case, so that names that differ only in case share a stripe. On Windows and macOS such names
    /// share a directory, so they must share the lock.
    /// </summary>
    internal static int GetStripe(string semaphoreDir)
    {
        string key = Path.GetFileName(semaphoreDir).ToUpperInvariant();
        uint hash = 2166136261;
        foreach (char c in key)
        {
            hash ^= c;
            hash *= 16777619;
        }
        return (int)(hash % StripeCount);
    }

    /// <summary>
    /// Removes the directories of names whose holders all expired, each by the slot timeout that it
    /// gave, and the directories of names without holders. The provider calls it from an
    /// acquisition, at most once in <see cref="ExpiredNameCleanupInterval"/>; tests call it directly.
    /// </summary>
    /// <remarks>
    /// The directories are processed in name order. When the work takes longer than
    /// <see cref="ExpiredNameCleanupBudget"/>, the call stops after the current directory, and the
    /// next call continues after it. So one acquisition is not delayed for long, also when the
    /// directory has many names (for example the names of an earlier version, after an upgrade).
    /// </remarks>
    /// <returns>True if all directories were processed; false if the call stopped on the budget.</returns>
    internal async Task<bool> CleanUpExpiredNamesAsync()
    {
        string[] directories;
        try
        {
            directories = Directory.GetDirectories(options.DirectoryPath);
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }

        // Only directories that can belong to a semaphore name. This also skips the stripe directory.
        string[] names = directories
            .Where(directory => IsSemaphoreDirectoryName(Path.GetFileName(directory)))
            .Where(directory => cleanupResumeAfter == null || string.CompareOrdinal(directory, cleanupResumeAfter) > 0)
            .Order(StringComparer.Ordinal)
            .ToArray();

        Stopwatch stopwatch = Stopwatch.StartNew();
        for (int i = 0; i < names.Length; i++)
        {
            if (isDisposed)
                return true;

            await CleanUpNameDirectoryAsync(names[i]);

            // Stop on the budget, unless this was the last directory. The next call continues
            // after this directory.
            if (i < names.Length - 1 && stopwatch.Elapsed >= ExpiredNameCleanupBudget)
            {
                cleanupResumeAfter = names[i];
                return false;
            }
        }

        cleanupResumeAfter = null;
        return true;
    }

    private async Task CleanUpNameDirectoryAsync(string semaphoreDir)
    {
        try
        {
            // A first check without the lock, so that names in use cost no lock.
            if (!HasOnlyExpiredHolders(semaphoreDir))
                return;

            int stripe = GetStripe(semaphoreDir);
            await using FileStream stripeLock = await AcquireStripeLockAsync(stripe, CancellationToken.None);

            // Check again: a holder can have acquired a slot or sent a heartbeat in the meantime.
            if (!HasOnlyExpiredHolders(semaphoreDir))
                return;

            foreach (string filePath in GetHolderFiles(semaphoreDir))
            {
                File.Delete(filePath);
                logger.LogDebug("Cleaned up expired holder file {FilePath}", filePath);
            }

            TryRemoveNameDirectory(semaphoreDir, stripe);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Error cleaning up semaphore directory {DirectoryPath}", semaphoreDir);
        }
    }

    private async Task CleanUpExpiredNamesIfDueAsync()
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        if (now.UtcTicks - Interlocked.Read(ref lastCleanupTicks) < ExpiredNameCleanupInterval.Ticks)
            return;

        // One cleanup at a time in this provider instance.
        if (Interlocked.CompareExchange(ref isCleaningUp, 1, 0) != 0)
            return;

        try
        {
            // If the cleanup stopped on the budget, the next acquisition continues it.
            if (await CleanUpExpiredNamesAsync())
                Interlocked.Exchange(ref lastCleanupTicks, now.UtcTicks);
        }
        catch (Exception ex)
        {
            // The cleanup must never fail the acquisition that started it.
            logger.LogWarning(ex, "Error cleaning up expired semaphore names");
            Interlocked.Exchange(ref lastCleanupTicks, now.UtcTicks);
        }
        finally
        {
            Interlocked.Exchange(ref isCleaningUp, 0);
        }
    }

    // True if no holder of the name is active: each holder file is corrupt or expired by the slot
    // timeout in the file. A holder file without a slot timeout (from an earlier version) counts as
    // active, because its timeout is not known; it is cleaned up when the name is acquired again.
    private bool HasOnlyExpiredHolders(string semaphoreDir)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        foreach (string filePath in GetHolderFiles(semaphoreDir))
        {
            HolderFileContent? holder = ReadHolderFile(filePath);
            if (holder == null)
                continue;
            if (holder.SlotTimeout is not { } slotTimeout || holder.LastHeartbeat >= now.Subtract(slotTimeout))
                return false;
        }
        return true;
    }

    private static bool IsSemaphoreDirectoryName(string name) =>
        name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    /// <summary>
    /// Removes the directory of a name if it has no holder files. The caller must hold the lock of
    /// the stripe. The removal is best effort: if it fails, the directory stays until the next
    /// release or cleanup, and the error is logged, not passed on.
    /// </summary>
    private void TryRemoveNameDirectory(string semaphoreDir, int stripe)
    {
        try
        {
            if (!Directory.Exists(semaphoreDir) || GetHolderFiles(semaphoreDir).Length > 0)
                return;

            // The counter of an earlier version must not be lost with the directory.
            if (!MoveLegacyCounterToStripe(semaphoreDir, stripe))
                return;

            // Delete only the files that this provider or an earlier version left. A file that is
            // not known (for example a holder file with another file extension) makes the delete of
            // the directory fail, and the directory stays.
            DeleteFileIfExists(Path.Combine(semaphoreDir, LockFileName));
            foreach (string tempFile in Directory.GetFiles(semaphoreDir, "*.tmp-*"))
            {
                // Writes happen only under the stripe lock, so a temporary file here was left by a
                // process that stopped during a write.
                DeleteFileIfExists(tempFile);
            }

            DeleteNameDirectory(semaphoreDir);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not remove the semaphore directory {DirectoryPath}", semaphoreDir);
        }
    }

    // On Windows the delete fails for a short time while another process has a handle in the
    // directory, for example a reader of the holders. So it is tried again a few times. If it still
    // fails, the directory stays until the next release or cleanup.
    private void DeleteNameDirectory(string semaphoreDir)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                DeleteDirectory(semaphoreDir);
                logger.LogDebug("Removed semaphore directory {DirectoryPath}", semaphoreDir);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= maxFileSystemAttempts)
                {
                    logger.LogDebug(ex, "Could not remove semaphore directory {DirectoryPath}; it is removed later", semaphoreDir);
                    return;
                }

                Thread.Sleep(20 * attempt);
            }
        }
    }

    private static void DeleteFileIfExists(string filePath)
    {
        if (File.Exists(filePath))
            File.Delete(filePath);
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

    private string GetStripeDirectory() => Path.Combine(options.DirectoryPath, StripeDirectoryName);

    private string GetStripeCounterPath(int stripe) =>
        Path.Combine(GetStripeDirectory(), FormatStripe(stripe) + stripeCounterExtension);

    private static string FormatStripe(int stripe) => stripe.ToString("D3", CultureInfo.InvariantCulture);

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

    private void CleanupExpiredHolders(string semaphoreDir, DateTimeOffset expiryTime)
    {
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

    // Returns the holder files of a semaphore, or none if the directory does not exist. The
    // directory can be removed at any time by another process, also during a read without the lock.
    // The lock file and the counter file of earlier versions are not holder files, also when the
    // configured file extension matches their names. This is important for the cleanup, which
    // deletes a holder file that it cannot parse.
    private string[] GetHolderFiles(string semaphoreDir)
    {
        string[] files;
        try
        {
            files = Directory.GetFiles(semaphoreDir, $"*{options.FileExtension}");
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }

        return files
            .Where(filePath =>
            {
                string fileName = Path.GetFileName(filePath);
                return !string.Equals(fileName, LockFileName, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(fileName, FencingTokenFileName, StringComparison.OrdinalIgnoreCase);
            })
            .ToArray();
    }

    /// <summary>
    /// Increments the fencing token counter of a stripe and returns the new value. The caller must
    /// hold the lock of the stripe. If the directory of the name still has the counter file of an
    /// earlier version, the new token is also larger than that counter, and the old file is deleted.
    /// </summary>
    /// <returns>
    /// The new token, or null if a counter file exists but cannot be read. The file is then left as
    /// it is: the provider does not start the counter again, because a token that is not larger than
    /// an earlier token is worse than no token.
    /// </returns>
    private long? TakeNextFencingToken(int stripe, string semaphoreDir, string semaphoreName)
    {
        string stripeCounterPath = GetStripeCounterPath(stripe);
        string legacyCounterPath = Path.Combine(semaphoreDir, FencingTokenFileName);

        if (!TryReadCounter(stripeCounterPath, semaphoreName, out long lastToken, out _)
            || !TryReadCounter(legacyCounterPath, semaphoreName, out long legacyToken, out bool legacyExists))
        {
            return null;
        }

        long nextToken = Math.Max(lastToken, legacyToken) + 1;

        // Write the stripe counter first, then delete the old file. If the process stops between
        // the two steps, both files exist, and the next token is still larger than both.
        WriteFile(stripeCounterPath, nextToken.ToString(CultureInfo.InvariantCulture));
        if (legacyExists)
            File.Delete(legacyCounterPath);

        return nextToken;
    }

    /// <summary>
    /// Moves the counter file of an earlier version from the directory of a name into the counter of
    /// the stripe: the stripe counter becomes at least the old value. The caller must hold the lock
    /// of the stripe.
    /// </summary>
    /// <returns>
    /// False if a counter cannot be read. The directory must then stay, so that the old value is not lost.
    /// </returns>
    private bool MoveLegacyCounterToStripe(string semaphoreDir, int stripe)
    {
        string legacyCounterPath = Path.Combine(semaphoreDir, FencingTokenFileName);
        if (!File.Exists(legacyCounterPath))
            return true;

        string semaphoreName = Path.GetFileName(semaphoreDir);
        string stripeCounterPath = GetStripeCounterPath(stripe);
        if (!TryReadCounter(legacyCounterPath, semaphoreName, out long legacyToken, out _)
            || !TryReadCounter(stripeCounterPath, semaphoreName, out long lastToken, out _))
        {
            return false;
        }

        if (legacyToken > lastToken)
            WriteFile(stripeCounterPath, legacyToken.ToString(CultureInfo.InvariantCulture));
        File.Delete(legacyCounterPath);
        return true;
    }

    // Reads a counter file. A file that does not exist counts as 0. Returns false, and logs an
    // error, if the file exists but does not contain a number that can be incremented.
    private bool TryReadCounter(string counterPath, string semaphoreName, out long value, out bool exists)
    {
        value = 0;
        exists = File.Exists(counterPath);
        if (!exists)
            return true;

        string content = File.ReadAllText(counterPath).Trim();
        if (long.TryParse(content, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value != long.MaxValue)
            return true;

        logger.LogError(
            "The fencing token file {FilePath} of semaphore {SemaphoreName} does not contain a valid number. Fencing tokens are not available until the file is repaired",
            counterPath, semaphoreName);
        value = 0;
        return false;
    }

    private int CountActiveHolders(string semaphoreDir, DateTimeOffset expiryTime)
    {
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

    private void WriteHolderFile(string filePath, HolderFileContent content)
    {
        string json = JsonSerializer.Serialize(content, new JsonSerializerOptions { WriteIndented = true });
        WriteFile(filePath, json);
    }

    // On Windows the replace fails for a short time while another process has the target file
    // open, for example a virus scanner that reads the file that was written a moment ago. The
    // fencing token file is replaced on each new acquisition, so this is tried again a few times
    // before the error is passed on.
    private static void ReplaceFile(string tempPath, string filePath)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(tempPath, filePath, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < maxFileSystemAttempts && (ex is IOException or UnauthorizedAccessException))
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
