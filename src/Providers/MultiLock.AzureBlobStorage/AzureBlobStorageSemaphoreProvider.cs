using System.Text;
using System.Text.Json;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiLock.Exceptions;

namespace MultiLock.AzureBlobStorage;

/// <summary>
/// Azure Blob Storage implementation of the semaphore provider.
/// Uses a blob to store holder information with optimistic concurrency (ETags) for atomic updates.
/// </summary>
/// <remarks>
/// <para>
/// Fencing tokens come from a counter blob per semaphore (<c>{name}.fencing-token</c>) in the same
/// container. The provider increments the counter with a conditional write (ETag), after it read
/// the holders blob and before it writes the new holder with a conditional write. Thus a later
/// acquisition always has a larger token. An attempt that loses the conditional write of the
/// holders blob does not use its token, so the tokens of one semaphore have gaps.
/// </para>
/// <para>
/// The counter is in its own blob because an earlier version of this library replaces the holders
/// blob and would remove a counter in it. Do not delete the counter blob: without it the tokens
/// start again at 1. If the blob cannot be read as a number, the provider continues to work and
/// the token is <see langword="null"/>.
/// </para>
/// </remarks>
public sealed class AzureBlobStorageSemaphoreProvider : IFencingTokenSemaphoreProvider
{
    private readonly AzureBlobStorageSemaphoreOptions options;
    private readonly ILogger<AzureBlobStorageSemaphoreProvider> logger;
    private readonly TimeProvider timeProvider;
    private readonly BlobServiceClient blobServiceClient;
    private readonly SemaphoreSlim initializationLock = new(1, 1);
    private volatile bool isInitialized;
    private volatile bool isDisposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="AzureBlobStorageSemaphoreProvider"/> class.
    /// </summary>
    /// <param name="options">The Azure Blob Storage options.</param>
    /// <param name="logger">The logger.</param>
    /// <remarks>The provider uses the system clock (<see cref="TimeProvider.System"/>).</remarks>
    public AzureBlobStorageSemaphoreProvider(
        IOptions<AzureBlobStorageSemaphoreOptions> options,
        ILogger<AzureBlobStorageSemaphoreProvider> logger)
        : this(options, logger, TimeProvider.System)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AzureBlobStorageSemaphoreProvider"/> class that uses the given clock.
    /// </summary>
    /// <param name="options">The provider options.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="timeProvider">
    /// The clock for lease timestamps and expiry. Give the service the same clock, so that the service and the
    /// provider agree on when a lease expires. The dependency injection methods do this.
    /// </param>
    [ActivatorUtilitiesConstructor]
    public AzureBlobStorageSemaphoreProvider(
        IOptions<AzureBlobStorageSemaphoreOptions> options,
        ILogger<AzureBlobStorageSemaphoreProvider> logger,
        TimeProvider timeProvider)
    {
        this.options = options.Value;
        this.logger = logger;
        this.timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

        this.options.Validate();

        blobServiceClient = new BlobServiceClient(this.options.ConnectionString);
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

        try
        {
            await EnsureInitializedAsync(cancellationToken);

            for (int attempt = 0; attempt < options.MaxRetryAttempts; attempt++)
            {
                BlobClient blobClient = await GetBlobClientAsync(semaphoreName, cancellationToken);
                (SemaphoreData data, ETag etag) = await ReadSemaphoreDataAsync(blobClient, cancellationToken);

                DateTimeOffset now = timeProvider.GetUtcNow();
                DateTimeOffset expiryTime = now.Subtract(slotTimeout);

                // Remove expired holders
                data.Holders.RemoveAll(h => h.LastHeartbeat < expiryTime);

                // Check if holder already exists (renewal)
                HolderData? existingHolder = data.Holders.Find(h => h.HolderId == holderId);
                if (existingHolder != null)
                {
                    existingHolder.LastHeartbeat = now;
                    existingHolder.Metadata = new Dictionary<string, string>(metadata);

                    if (await TryWriteSemaphoreDataAsync(blobClient, data, etag, cancellationToken))
                    {
                        logger.LogInformation("Renewed slot for holder {HolderId} in semaphore {SemaphoreName}",
                            holderId, semaphoreName);
                        // A renewal keeps the token of the slot.
                        return SemaphoreAcquireResult.Success(existingHolder.FencingToken);
                    }

                    await DelayBeforeRetryAsync(attempt, cancellationToken); // Retry on conflict
                    continue;
                }

                // Check if there's room
                if (data.Holders.Count >= maxCount)
                {
                    logger.LogDebug("Failed to acquire slot for holder {HolderId} in semaphore {SemaphoreName} - full ({CurrentCount}/{MaxCount})",
                        holderId, semaphoreName, data.Holders.Count, maxCount);
                    return SemaphoreAcquireResult.NotAcquired;
                }

                // Take a new fencing token in each attempt, after the read of the holders blob and
                // before its conditional write. A holder that acquires later has read the holders
                // blob after this write, so it took its token after this one and its token is
                // larger. A token from an earlier attempt must not be used again: another holder
                // can have acquired a slot with a larger token in the meantime.
                (bool counterAvailable, long? fencingToken) = await TryTakeNextFencingTokenAsync(semaphoreName, cancellationToken);
                if (!counterAvailable)
                {
                    await DelayBeforeRetryAsync(attempt, cancellationToken); // Retry on conflict
                    continue;
                }

                // Add new holder
                data.Holders.Add(new HolderData
                {
                    HolderId = holderId,
                    AcquiredAt = now,
                    LastHeartbeat = now,
                    Metadata = new Dictionary<string, string>(metadata),
                    FencingToken = fencingToken
                });

                if (await TryWriteSemaphoreDataAsync(blobClient, data, etag, cancellationToken))
                {
                    logger.LogInformation("Acquired slot for holder {HolderId} in semaphore {SemaphoreName}",
                        holderId, semaphoreName);
                    return SemaphoreAcquireResult.Success(fencingToken);
                }

                await DelayBeforeRetryAsync(attempt, cancellationToken); // Retry on conflict
            }

            // Exhausting the retry budget under contention is not an error: report the slot as
            // unacquired and let the caller retry on its normal acquisition interval.
            logger.LogWarning("Failed to acquire slot for holder {HolderId} in semaphore {SemaphoreName} after {MaxRetries} attempts",
                holderId, semaphoreName, options.MaxRetryAttempts);
            return SemaphoreAcquireResult.NotAcquired;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error acquiring slot for holder {HolderId} in semaphore {SemaphoreName}",
                holderId, semaphoreName);
            throw new SemaphoreProviderException("Failed to acquire semaphore slot", ex);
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

        try
        {
            await EnsureInitializedAsync(cancellationToken);

            for (int attempt = 0; attempt < options.MaxRetryAttempts; attempt++)
            {
                BlobClient blobClient = await GetBlobClientAsync(semaphoreName, cancellationToken);
                (SemaphoreData data, ETag etag) = await ReadSemaphoreDataAsync(blobClient, cancellationToken);

                int removed = data.Holders.RemoveAll(h => h.HolderId == holderId);
                if (removed == 0)
                {
                    logger.LogDebug("Holder {HolderId} not found in semaphore {SemaphoreName}", holderId, semaphoreName);
                    return;
                }

                if (await TryWriteSemaphoreDataAsync(blobClient, data, etag, cancellationToken))
                {
                    logger.LogInformation("Released slot for holder {HolderId} in semaphore {SemaphoreName}",
                        holderId, semaphoreName);
                    return;
                }

                await DelayBeforeRetryAsync(attempt, cancellationToken); // Retry on conflict
            }

            // Unlike acquire, a failed release must not be swallowed: the slot would otherwise
            // linger until its heartbeat times out, blocking other holders. Surface the failure so
            // the caller (and the service's retry policy) can react.
            throw new SemaphoreProviderException(
                $"Failed to release semaphore slot for holder '{holderId}' in semaphore '{semaphoreName}' " +
                $"after {options.MaxRetryAttempts} attempts due to repeated ETag conflicts.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not SemaphoreException)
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

        try
        {
            await EnsureInitializedAsync(cancellationToken);

            for (int attempt = 0; attempt < options.MaxRetryAttempts; attempt++)
            {
                BlobClient blobClient = await GetBlobClientAsync(semaphoreName, cancellationToken);
                (SemaphoreData data, ETag etag) = await ReadSemaphoreDataAsync(blobClient, cancellationToken);

                HolderData? holder = data.Holders.Find(h => h.HolderId == holderId);
                if (holder == null)
                {
                    logger.LogWarning("Heartbeat update failed for holder {HolderId} in semaphore {SemaphoreName} - not a holder",
                        holderId, semaphoreName);
                    return false;
                }

                holder.LastHeartbeat = timeProvider.GetUtcNow();
                holder.Metadata = new Dictionary<string, string>(metadata);

                if (await TryWriteSemaphoreDataAsync(blobClient, data, etag, cancellationToken))
                {
                    logger.LogDebug("Updated heartbeat for holder {HolderId} in semaphore {SemaphoreName}",
                        holderId, semaphoreName);
                    return true;
                }

                await DelayBeforeRetryAsync(attempt, cancellationToken); // Retry on conflict
            }

            return false;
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

        try
        {
            await EnsureInitializedAsync(cancellationToken);
            BlobClient blobClient = await GetBlobClientAsync(semaphoreName, cancellationToken);
            (SemaphoreData data, _) = await ReadSemaphoreDataAsync(blobClient, cancellationToken);
            DateTimeOffset expiryTime = timeProvider.GetUtcNow().Subtract(slotTimeout);
            return data.Holders.Count(h => h.LastHeartbeat >= expiryTime);
        }
        catch (OperationCanceledException)
        {
            throw;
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

        try
        {
            await EnsureInitializedAsync(cancellationToken);
            BlobClient blobClient = await GetBlobClientAsync(semaphoreName, cancellationToken);
            (SemaphoreData data, _) = await ReadSemaphoreDataAsync(blobClient, cancellationToken);

            return data.Holders
                .Select(h => new SemaphoreHolder(h.HolderId, h.AcquiredAt, h.LastHeartbeat, h.Metadata) { FencingToken = h.FencingToken })
                .ToList();
        }
        catch (OperationCanceledException)
        {
            throw;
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

        try
        {
            await EnsureInitializedAsync(cancellationToken);
            BlobClient blobClient = await GetBlobClientAsync(semaphoreName, cancellationToken);
            (SemaphoreData data, _) = await ReadSemaphoreDataAsync(blobClient, cancellationToken);
            return data.Holders.Exists(h => h.HolderId == holderId);
        }
        catch (OperationCanceledException)
        {
            throw;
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
            BlobContainerClient containerClient = blobServiceClient.GetBlobContainerClient(options.ContainerName);
            await containerClient.GetPropertiesAsync(cancellationToken: cancellationToken);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Health check failed for Azure Blob Storage semaphore provider");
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
        throw new ObjectDisposedException(nameof(AzureBlobStorageSemaphoreProvider));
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

            if (options.AutoCreateContainer)
            {
                BlobContainerClient containerClient = blobServiceClient.GetBlobContainerClient(options.ContainerName);
                await containerClient.CreateIfNotExistsAsync(cancellationToken: cancellationToken);
                logger.LogInformation("Container {ContainerName} created or verified", options.ContainerName);
            }

            isInitialized = true;
        }
        finally
        {
            initializationLock.Release();
        }
    }

    // Exponential backoff with jitter between optimistic-concurrency (ETag) conflict retries.
    // Without a delay, contending callers re-read and re-write in a tight loop, amplifying
    // contention and burning the (small) retry budget against each other.
    // The delay waits for other writers of the blob, not for lease time, so it uses real time and not the
    // injected TimeProvider.
    private static Task DelayBeforeRetryAsync(int attempt, CancellationToken cancellationToken)
    {
        double baseMs = 25 * Math.Pow(2, attempt);
        double jitterMs = Random.Shared.NextDouble() * 25;
        double cappedMs = Math.Min(baseMs + jitterMs, 1000);
        return Task.Delay(TimeSpan.FromMilliseconds(cappedMs), cancellationToken);
    }

    private async Task<BlobClient> GetBlobClientAsync(string semaphoreName, CancellationToken cancellationToken)
    {
        BlobContainerClient containerClient = blobServiceClient.GetBlobContainerClient(options.ContainerName);
        string blobName = $"{semaphoreName}.json";
        BlobClient blobClient = containerClient.GetBlobClient(blobName);

        if (await blobClient.ExistsAsync(cancellationToken)) return blobClient;

        try
        {
            var emptyData = new SemaphoreData { Holders = [] };
            string json = JsonSerializer.Serialize(emptyData);
            byte[] content = Encoding.UTF8.GetBytes(json);
            await blobClient.UploadAsync(new BinaryData(content), cancellationToken: cancellationToken);
        }
        catch (RequestFailedException ex) when (ex.Status == 409)
        {
            // Blob was created by another instance, ignore
        }

        return blobClient;
    }

    /// <summary>
    /// Increments the fencing token counter blob of a semaphore with a conditional write.
    /// </summary>
    /// <returns>
    /// <c>(true, token)</c> when the counter was incremented. <c>(true, null)</c> when the counter
    /// blob exists but does not contain a valid number: the blob is then left as it is, because a
    /// token that is not larger than an earlier token is worse than no token. <c>(false, null)</c>
    /// when another writer changed the counter at the same time; the caller must try again.
    /// </returns>
    private async Task<(bool Available, long? Token)> TryTakeNextFencingTokenAsync(
        string semaphoreName,
        CancellationToken cancellationToken)
    {
        BlobContainerClient containerClient = blobServiceClient.GetBlobContainerClient(options.ContainerName);
        BlobClient counterBlob = containerClient.GetBlobClient($"{semaphoreName}.fencing-token");

        long lastToken = 0;
        var conditions = new BlobRequestConditions();

        try
        {
            Response<BlobDownloadResult> response = await counterBlob.DownloadContentAsync(cancellationToken: cancellationToken);
            string content = response.Value.Content.ToString().Trim();

            if (!long.TryParse(content, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out lastToken)
                || lastToken == long.MaxValue)
            {
                logger.LogError(
                    "The fencing token blob {BlobName} does not contain a valid number. Fencing tokens are not available until the blob is repaired",
                    counterBlob.Name);
                return (true, null);
            }

            conditions.IfMatch = response.Value.Details.ETag;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // First acquisition of this semaphore: create the counter, but only if no other
            // writer created it in the meantime.
            conditions.IfNoneMatch = ETag.All;
        }

        long nextToken = lastToken + 1;

        try
        {
            await counterBlob.UploadAsync(
                new BinaryData(Encoding.UTF8.GetBytes(nextToken.ToString(System.Globalization.CultureInfo.InvariantCulture))),
                new BlobUploadOptions { Conditions = conditions },
                cancellationToken);
            return (true, nextToken);
        }
        catch (RequestFailedException ex) when (ex.Status is 409 or 412)
        {
            // Another writer changed or created the counter at the same time.
            return (false, null);
        }
    }

    private async Task<(SemaphoreData Data, ETag ETag)> ReadSemaphoreDataAsync(
        BlobClient blobClient,
        CancellationToken cancellationToken)
    {
        Response<BlobDownloadResult> response = await blobClient.DownloadContentAsync(cancellationToken: cancellationToken);
        SemaphoreData? data = JsonSerializer.Deserialize<SemaphoreData>(response.Value.Content.ToString());
        if (data == null)
            logger.LogWarning("Semaphore blob {BlobName} contained content that could not be deserialized; treating it as empty",
                blobClient.Name);
        return (data ?? new SemaphoreData { Holders = [] }, response.Value.Details.ETag);
    }

    private async Task<bool> TryWriteSemaphoreDataAsync(
        BlobClient blobClient,
        SemaphoreData data,
        ETag etag,
        CancellationToken cancellationToken)
    {
        try
        {
            string json = JsonSerializer.Serialize(data);
            byte[] content = Encoding.UTF8.GetBytes(json);
            var conditions = new BlobRequestConditions { IfMatch = etag };
            await blobClient.UploadAsync(
                new BinaryData(content),
                new BlobUploadOptions { Conditions = conditions },
                cancellationToken);
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status == 412)
        {
            // Precondition failed - ETag mismatch
            return false;
        }
    }

    /// <summary>
    /// Internal class to represent semaphore data stored in blob.
    /// </summary>
    private sealed class SemaphoreData
    {
        public List<HolderData> Holders { get; set; } = [];
    }

    /// <summary>
    /// Internal class to represent holder data.
    /// </summary>
    private sealed class HolderData
    {
        public string HolderId { get; set; } = string.Empty;
        public DateTimeOffset AcquiredAt { get; set; }
        public DateTimeOffset LastHeartbeat { get; set; }
        public Dictionary<string, string> Metadata { get; set; } = new();

        // Null for a holder that an earlier version of this library wrote.
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public long? FencingToken { get; set; }
    }
}
