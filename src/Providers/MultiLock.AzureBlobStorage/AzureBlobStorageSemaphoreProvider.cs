﻿using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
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
/// The holders of a semaphore are in the blob <c>{name}.json</c>. The provider deletes this blob
/// when its last holder is released, with a conditional delete (ETag), so that a name that is not
/// in use leaves no blob in the container. A query (count, holders, holding) does not create the blob.
/// </para>
/// <para>
/// Fencing tokens come from a fixed set of <see cref="FencingTokenBucketCount"/> counter blobs
/// (<c>fencing-token-buckets/000</c> to <c>fencing-token-buckets/255</c>). A stable hash (SHA-256) of the
/// semaphore name selects the counter of the name, so all processes use the same counter for a name and
/// the number of counter blobs does not grow with the number of names. Several names share a counter;
/// a token is still larger than every earlier token of the same name.
/// </para>
/// <para>
/// The provider takes a token after it read the holders blob and before it writes the new holder with
/// a conditional write on the ETag of that read. Thus a later acquisition always has a larger token. An
/// attempt that loses the conditional write of the holders blob does not use its token, so the tokens
/// have gaps.
/// </para>
/// <para>
/// Earlier versions kept one counter blob for each name (<c>{name}.fencing-token</c>). When the provider
/// finds such a blob, it sets the counter of the bucket to at least the value of the old blob before it
/// issues the token, and only after that write it deletes the old blob (conditional on its ETag). If the
/// process stops between the two steps, the old blob stays and the next acquisition does the same again.
/// </para>
/// <para>
/// Do not delete the counter blobs: without them the tokens start again at 1. If a counter blob cannot
/// be read as a number, the provider continues to work and the token is <see langword="null"/>.
/// </para>
/// </remarks>
public sealed class AzureBlobStorageSemaphoreProvider : IFencingTokenSemaphoreProvider
{
    /// <summary>
    /// The number of fencing token counter blobs in a container. This value and the hash in
    /// <see cref="GetFencingTokenBucket"/> are part of the storage format: if a name moved to another
    /// counter, its tokens could go back. Do not change them.
    /// </summary>
    internal const int FencingTokenBucketCount = 256;

    private const string fencingTokenBucketPrefix = "fencing-token-buckets/";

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

    /// <summary>
    /// Test hook: called with the name of the holders blob after a new holder got its token and
    /// before the conditional write of the holders blob.
    /// </summary>
    internal Func<string, CancellationToken, Task>? BeforeHoldersWriteHook { get; set; }

    /// <summary>
    /// Test hook: called with the name of the old counter blob after the bucket counter was written
    /// and before the old counter blob is deleted. Called only when an old counter blob exists.
    /// </summary>
    internal Func<string, CancellationToken, Task>? BeforeOldCounterDeleteHook { get; set; }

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

        BlobClient blobClient = GetHoldersBlobClient(semaphoreName);

        // The ETag of the last version of the holders blob that this call saw with no holders. If the
        // call ends without a write, it deletes that version, so that it leaves no empty blob.
        ETag? emptyVersion = null;

        try
        {
            await EnsureInitializedAsync(cancellationToken);

            for (int attempt = 0; attempt < options.MaxRetryAttempts; attempt++)
            {
                // A holder is written only with a conditional write on the ETag of a version that was
                // read before the token was taken. If the blob does not exist, an empty blob is created
                // first: a create of a missing blob has no version to compare with, and a token taken
                // before it could be smaller than the token of a holder that came and went meanwhile.
                (SemaphoreData data, ETag etag)? read = await ReadOrCreateSemaphoreDataAsync(blobClient, cancellationToken);
                if (read == null)
                {
                    await DelayBeforeRetryAsync(attempt, cancellationToken); // Created and deleted by others
                    continue;
                }

                (SemaphoreData data, ETag etag) = read.Value;

                DateTimeOffset now = timeProvider.GetUtcNow();
                DateTimeOffset expiryTime = now.Subtract(slotTimeout);

                // Remove expired holders
                data.Holders.RemoveAll(h => h.LastHeartbeat < expiryTime);
                emptyVersion = data.Holders.Count == 0 ? etag : null;

                // Check if holder already exists (renewal)
                HolderData? existingHolder = data.Holders.Find(h => h.HolderId == holderId);
                if (existingHolder != null)
                {
                    existingHolder.LastHeartbeat = now;
                    existingHolder.Metadata = new Dictionary<string, string>(metadata);

                    if (await TryStoreSemaphoreDataAsync(blobClient, data, etag, cancellationToken))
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

                if (BeforeHoldersWriteHook != null)
                    await BeforeHoldersWriteHook(blobClient.Name, cancellationToken);

                if (await TryStoreSemaphoreDataAsync(blobClient, data, etag, cancellationToken))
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
            await TryDeleteEmptyVersionAsync(blobClient, emptyVersion);
            return SemaphoreAcquireResult.NotAcquired;
        }
        catch (OperationCanceledException)
        {
            await TryDeleteEmptyVersionAsync(blobClient, emptyVersion);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error acquiring slot for holder {HolderId} in semaphore {SemaphoreName}",
                holderId, semaphoreName);
            await TryDeleteEmptyVersionAsync(blobClient, emptyVersion);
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
            BlobClient blobClient = GetHoldersBlobClient(semaphoreName);

            for (int attempt = 0; attempt < options.MaxRetryAttempts; attempt++)
            {
                (SemaphoreData data, ETag etag)? read = await ReadSemaphoreDataAsync(blobClient, cancellationToken);
                if (read == null)
                {
                    logger.LogDebug("Holder {HolderId} not found in semaphore {SemaphoreName}", holderId, semaphoreName);
                    return;
                }

                (SemaphoreData data, ETag etag) = read.Value;

                int removed = data.Holders.RemoveAll(h => h.HolderId == holderId);
                if (removed == 0)
                {
                    logger.LogDebug("Holder {HolderId} not found in semaphore {SemaphoreName}", holderId, semaphoreName);

                    // An empty blob that an interrupted acquisition left: remove it.
                    if (data.Holders.Count == 0)
                        await TryDeleteEmptyVersionAsync(blobClient, etag);
                    return;
                }

                // The last holder deletes the blob, so that a released name leaves no blob.
                if (await TryStoreSemaphoreDataAsync(blobClient, data, etag, cancellationToken))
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
            BlobClient blobClient = GetHoldersBlobClient(semaphoreName);

            for (int attempt = 0; attempt < options.MaxRetryAttempts; attempt++)
            {
                (SemaphoreData data, ETag etag)? read = await ReadSemaphoreDataAsync(blobClient, cancellationToken);
                HolderData? holder = read?.data.Holders.Find(h => h.HolderId == holderId);
                if (read == null || holder == null)
                {
                    logger.LogWarning("Heartbeat update failed for holder {HolderId} in semaphore {SemaphoreName} - not a holder",
                        holderId, semaphoreName);
                    return false;
                }

                holder.LastHeartbeat = timeProvider.GetUtcNow();
                holder.Metadata = new Dictionary<string, string>(metadata);

                if (await TryStoreSemaphoreDataAsync(blobClient, read.Value.data, read.Value.etag, cancellationToken))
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
            SemaphoreData data = await ReadHoldersOrEmptyAsync(semaphoreName, cancellationToken);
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
            SemaphoreData data = await ReadHoldersOrEmptyAsync(semaphoreName, cancellationToken);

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
            SemaphoreData data = await ReadHoldersOrEmptyAsync(semaphoreName, cancellationToken);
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

    /// <summary>
    /// Gets the index of the fencing token counter blob of a semaphore name: the first four bytes of the
    /// SHA-256 hash of the UTF-8 name, read as a big-endian number, modulo <see cref="FencingTokenBucketCount"/>.
    /// </summary>
    /// <remarks>
    /// The result must be the same in all processes and all versions. Do not use
    /// <see cref="string.GetHashCode()"/>: it is different in each process.
    /// </remarks>
    /// <param name="semaphoreName">The semaphore name.</param>
    /// <returns>A number from 0 to <see cref="FencingTokenBucketCount"/> - 1.</returns>
    internal static int GetFencingTokenBucket(string semaphoreName)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(semaphoreName));
        return (int)(BinaryPrimitives.ReadUInt32BigEndian(hash) % FencingTokenBucketCount);
    }

    /// <summary>
    /// Gets the name of the fencing token counter blob of a semaphore name.
    /// </summary>
    /// <remarks>
    /// The name contains a <c>/</c>, which a semaphore name cannot contain, so it cannot be the
    /// holders blob or the old counter blob of a semaphore.
    /// </remarks>
    /// <param name="semaphoreName">The semaphore name.</param>
    /// <returns>For example <c>fencing-token-buckets/017</c>.</returns>
    internal static string GetFencingTokenBucketBlobName(string semaphoreName) =>
        fencingTokenBucketPrefix + GetFencingTokenBucket(semaphoreName).ToString("D3", CultureInfo.InvariantCulture);

    /// <summary>
    /// Gets the name of the counter blob that earlier versions kept for each semaphore name.
    /// </summary>
    /// <param name="semaphoreName">The semaphore name.</param>
    /// <returns><c>{name}.fencing-token</c>.</returns>
    internal static string GetOldFencingTokenBlobName(string semaphoreName) => $"{semaphoreName}.fencing-token";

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

    private BlobContainerClient GetContainerClient() => blobServiceClient.GetBlobContainerClient(options.ContainerName);

    private BlobClient GetHoldersBlobClient(string semaphoreName) =>
        GetContainerClient().GetBlobClient($"{semaphoreName}.json");

    private async Task<SemaphoreData> ReadHoldersOrEmptyAsync(string semaphoreName, CancellationToken cancellationToken)
    {
        (SemaphoreData data, ETag etag)? read = await ReadSemaphoreDataAsync(GetHoldersBlobClient(semaphoreName), cancellationToken);
        return read?.data ?? new SemaphoreData();
    }

    /// <summary>
    /// Reads the holders blob, and creates it empty if it does not exist.
    /// </summary>
    /// <returns>
    /// The holders and the ETag of the version that was read or created. <see langword="null"/> when
    /// another writer created the blob and deleted it again before it could be read; the caller must try again.
    /// </returns>
    private async Task<(SemaphoreData data, ETag etag)?> ReadOrCreateSemaphoreDataAsync(
        BlobClient blobClient,
        CancellationToken cancellationToken)
    {
        (SemaphoreData data, ETag etag)? read = await ReadSemaphoreDataAsync(blobClient, cancellationToken);
        if (read != null)
            return read;

        try
        {
            byte[] content = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new SemaphoreData()));
            Response<BlobContentInfo> created = await blobClient.UploadAsync(
                new BinaryData(content),
                new BlobUploadOptions { Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All } },
                cancellationToken);
            return (new SemaphoreData(), created.Value.ETag);
        }
        catch (RequestFailedException ex) when (ex.Status is 409 or 412)
        {
            // Another writer created the blob: read its version.
            return await ReadSemaphoreDataAsync(blobClient, cancellationToken);
        }
    }

    /// <summary>
    /// Takes the next fencing token for a semaphore from the counter blob of its bucket, with a
    /// conditional write. If the old counter blob of the name exists, the new token is also larger
    /// than its value, and the old blob is deleted after the bucket was written.
    /// </summary>
    /// <returns>
    /// <c>(true, token)</c> when the counter was incremented. <c>(true, null)</c> when a counter blob
    /// exists but does not contain a valid number: the blob is then left as it is, because a token
    /// that is not larger than an earlier token is worse than no token. <c>(false, null)</c> when
    /// other writers changed the bucket counter in each try; the caller must try again.
    /// </returns>
    private async Task<(bool Available, long? Token)> TryTakeNextFencingTokenAsync(
        string semaphoreName,
        CancellationToken cancellationToken)
    {
        BlobContainerClient containerClient = GetContainerClient();
        BlobClient bucketBlob = containerClient.GetBlobClient(GetFencingTokenBucketBlobName(semaphoreName));
        BlobClient oldBlob = containerClient.GetBlobClient(GetOldFencingTokenBlobName(semaphoreName));

        // Names that share a bucket compete for its counter. A conflict on the counter does not
        // change the holders blob, so try again here without reading the holders blob again: the
        // token is still taken after that read.
        for (int attempt = 0; attempt < options.MaxRetryAttempts; attempt++)
        {
            // Read both counters after the read of the holders blob. The old counter is read in each
            // try: a process with an earlier version can create or increment it at any time.
            Task<CounterValue> bucketRead = ReadCounterAsync(bucketBlob, cancellationToken);
            Task<CounterValue> oldRead = ReadCounterAsync(oldBlob, cancellationToken);
            CounterValue bucket = await bucketRead;
            CounterValue old = await oldRead;

            if (bucket.Invalid || old.Invalid)
                return (true, null);

            long nextToken = Math.Max(bucket.Value, old.Value) + 1;

            BlobRequestConditions conditions = bucket.ETag is { } bucketETag
                ? new BlobRequestConditions { IfMatch = bucketETag }
                : new BlobRequestConditions { IfNoneMatch = ETag.All };

            try
            {
                await bucketBlob.UploadAsync(
                    new BinaryData(Encoding.UTF8.GetBytes(nextToken.ToString(CultureInfo.InvariantCulture))),
                    new BlobUploadOptions { Conditions = conditions },
                    cancellationToken);
            }
            catch (RequestFailedException ex) when (ex.Status is 404 or 409 or 412)
            {
                // Another writer changed or created the counter at the same time.
                await DelayBeforeRetryAsync(attempt, cancellationToken);
                continue;
            }

            // The bucket is now larger than the old counter, so the old counter can go. Delete it only
            // after the write of the bucket: if the process stops before the delete, the old counter
            // stays and the next acquisition takes the larger of the two again. The delete is
            // conditional: if a process with an earlier version incremented the old counter after the
            // read, the delete fails, and the next acquisition reads the new value.
            if (old.ETag is { } oldETag)
            {
                if (BeforeOldCounterDeleteHook != null)
                    await BeforeOldCounterDeleteHook(oldBlob.Name, cancellationToken);

                try
                {
                    await oldBlob.DeleteAsync(
                        DeleteSnapshotsOption.IncludeSnapshots,
                        new BlobRequestConditions { IfMatch = oldETag },
                        cancellationToken);
                    logger.LogInformation("Moved the fencing token counter {OldBlobName} to {BucketBlobName}",
                        oldBlob.Name, bucketBlob.Name);
                }
                catch (RequestFailedException ex) when (ex.Status is 404 or 412)
                {
                    // Deleted or changed by another process; the next acquisition handles it.
                }
            }

            return (true, nextToken);
        }

        return (false, null);
    }

    private async Task<CounterValue> ReadCounterAsync(BlobClient counterBlob, CancellationToken cancellationToken)
    {
        try
        {
            Response<BlobDownloadResult> response = await counterBlob.DownloadContentAsync(cancellationToken: cancellationToken);
            string content = response.Value.Content.ToString().Trim();

            if (!long.TryParse(content, NumberStyles.None, CultureInfo.InvariantCulture, out long value)
                || value == long.MaxValue)
            {
                logger.LogError(
                    "The fencing token blob {BlobName} does not contain a valid number. Fencing tokens are not available until the blob is repaired",
                    counterBlob.Name);
                return new CounterValue(0, null, Invalid: true);
            }

            return new CounterValue(value, response.Value.Details.ETag, Invalid: false);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return new CounterValue(0, null, Invalid: false);
        }
    }

    /// <summary>
    /// Reads the holders blob.
    /// </summary>
    /// <returns>The holders and the ETag, or <see langword="null"/> if the blob does not exist.</returns>
    private async Task<(SemaphoreData data, ETag etag)?> ReadSemaphoreDataAsync(
        BlobClient blobClient,
        CancellationToken cancellationToken)
    {
        Response<BlobDownloadResult> response;
        try
        {
            response = await blobClient.DownloadContentAsync(cancellationToken: cancellationToken);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }

        SemaphoreData? data = JsonSerializer.Deserialize<SemaphoreData>(response.Value.Content.ToString());
        if (data == null)
            logger.LogWarning("Semaphore blob {BlobName} contained content that could not be deserialized; treating it as empty",
                blobClient.Name);
        return (data ?? new SemaphoreData(), response.Value.Details.ETag);
    }

    /// <summary>
    /// Writes the holders blob with a conditional write, or deletes it with a conditional delete if
    /// it has no holders.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> if the blob was changed or deleted after it was read; the caller must read it again.
    /// </returns>
    private static async Task<bool> TryStoreSemaphoreDataAsync(
        BlobClient blobClient,
        SemaphoreData data,
        ETag etag,
        CancellationToken cancellationToken)
    {
        var conditions = new BlobRequestConditions { IfMatch = etag };

        if (data.Holders.Count == 0)
        {
            try
            {
                await blobClient.DeleteAsync(DeleteSnapshotsOption.IncludeSnapshots, conditions, cancellationToken);
                return true;
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                // Another writer deleted it: it had no holders either.
                return true;
            }
            catch (RequestFailedException ex) when (ex.Status == 412)
            {
                return false;
            }
        }

        try
        {
            byte[] content = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(data));
            await blobClient.UploadAsync(
                new BinaryData(content),
                new BlobUploadOptions { Conditions = conditions },
                cancellationToken);
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status is 404 or 412)
        {
            // The ETag no longer matches, or the blob was deleted after it was read.
            return false;
        }
    }

    /// <summary>
    /// Deletes a version of the holders blob that has no holders, if it is still the current version.
    /// Errors are logged and ignored: a blob that stays is removed by the next release of the name.
    /// </summary>
    private async Task TryDeleteEmptyVersionAsync(BlobClient blobClient, ETag? emptyVersion)
    {
        if (emptyVersion is not { } etag)
            return;

        try
        {
            await blobClient.DeleteAsync(
                DeleteSnapshotsOption.IncludeSnapshots,
                new BlobRequestConditions { IfMatch = etag },
                CancellationToken.None);
        }
        catch (RequestFailedException ex) when (ex.Status is 404 or 412)
        {
            // Deleted or changed by another writer.
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not delete the empty semaphore blob {BlobName}", blobClient.Name);
        }
    }

    private readonly record struct CounterValue(long Value, ETag? ETag, bool Invalid);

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
