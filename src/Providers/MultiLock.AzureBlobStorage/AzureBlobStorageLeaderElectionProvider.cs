using System.Text;
using System.Text.Json;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiLock.Exceptions;

namespace MultiLock.AzureBlobStorage;

/// <summary>
/// Azure Blob Storage implementation of the leader election provider.
/// Uses blob leases to coordinate leadership across distributed instances.
/// </summary>
public sealed class AzureBlobStorageLeaderElectionProvider : ILeaderElectionProvider
{
    private readonly AzureBlobStorageLeaderElectionOptions options;
    private readonly ILogger<AzureBlobStorageLeaderElectionProvider> logger;
    private readonly TimeProvider timeProvider;
    private readonly BlobServiceClient blobServiceClient;
    private readonly SemaphoreSlim initializationLock = new(1, 1);
    private readonly Dictionary<string, string> activeLeases = new();
    private readonly object leaseLock = new();
    private volatile bool isInitialized;
    private volatile bool isDisposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="AzureBlobStorageLeaderElectionProvider"/> class.
    /// </summary>
    /// <param name="options">The Azure Blob Storage options.</param>
    /// <param name="logger">The logger.</param>
    /// <remarks>The provider uses the system clock (<see cref="TimeProvider.System"/>).</remarks>
    public AzureBlobStorageLeaderElectionProvider(
        IOptions<AzureBlobStorageLeaderElectionOptions> options,
        ILogger<AzureBlobStorageLeaderElectionProvider> logger)
        : this(options, logger, TimeProvider.System)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AzureBlobStorageLeaderElectionProvider"/> class that uses the given clock.
    /// </summary>
    /// <param name="options">The provider options.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="timeProvider">
    /// The clock for lease timestamps and expiry. Give the service the same clock, so that the service and the
    /// provider agree on when a lease expires. The dependency injection methods do this.
    /// </param>
    [ActivatorUtilitiesConstructor]
    public AzureBlobStorageLeaderElectionProvider(
        IOptions<AzureBlobStorageLeaderElectionOptions> options,
        ILogger<AzureBlobStorageLeaderElectionProvider> logger,
        TimeProvider timeProvider)
    {
        this.options = options.Value;
        this.logger = logger;
        this.timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

        this.options.Validate();

        blobServiceClient = new BlobServiceClient(this.options.ConnectionString);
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

        try
        {
            await EnsureInitializedAsync(cancellationToken);
            BlobClient blobClient = GetBlobClient(electionGroup);
            BlobLeaseClient? leaseClient = blobClient.GetBlobLeaseClient();

            // Try to acquire lease. A lease needs an existing blob: if there is none yet, create it and try again.
            Response<BlobLease>? leaseResponse;
            try
            {
                leaseResponse = await leaseClient.AcquireAsync(options.LeaseDuration, cancellationToken: cancellationToken);
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                await CreateBlobIfNotExistsAsync(blobClient, cancellationToken);
                leaseResponse = await leaseClient.AcquireAsync(options.LeaseDuration, cancellationToken: cancellationToken);
            }

            string? leaseId = leaseResponse.Value.LeaseId;

            // Update blob content with leader information
            var leaderData = new LeaderData
            {
                LeaderId = participantId,
                LeadershipAcquiredAt = timeProvider.GetUtcNow(),
                LastHeartbeat = timeProvider.GetUtcNow(),
                Metadata = new Dictionary<string, string>(metadata)
            };

            string json = JsonSerializer.Serialize(leaderData);
            byte[] content = Encoding.UTF8.GetBytes(json);

            // If-Match: * makes the write fail if the blob was deleted, instead of creating it again.
            var conditions = new BlobRequestConditions { LeaseId = leaseId, IfMatch = ETag.All };
            await blobClient.UploadAsync(
                new BinaryData(content),
                new BlobUploadOptions { Conditions = conditions },
                cancellationToken);

            // Store lease ID for later use
            lock (leaseLock)
            {
                activeLeases[electionGroup] = leaseId;
            }

            logger.LogInformation("Successfully acquired leadership for participant {ParticipantId} in group {ElectionGroup}",
                participantId, electionGroup);

            return true;
        }
        catch (RequestFailedException ex) when (ex.Status == 409 || ex.Status == 412)
        {
            // Lease already exists or precondition failed
            logger.LogDebug("Failed to acquire leadership for participant {ParticipantId} in group {ElectionGroup}: {Error}",
                participantId, electionGroup, ex.Message);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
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

        try
        {
            await EnsureInitializedAsync(cancellationToken);
            string? leaseId;
            lock (leaseLock)
            {
                if (!activeLeases.Remove(electionGroup, out leaseId))
                {
                    logger.LogWarning("No active lease found for participant {ParticipantId} in group {ElectionGroup}",
                        participantId, electionGroup);
                    return;
                }
            }

            try
            {
                BlobClient blobClient = GetBlobClient(electionGroup);
                BlobLeaseClient? leaseClient = blobClient.GetBlobLeaseClient(leaseId);

                await ClearLeaderDataAsync(blobClient, leaseId, electionGroup, participantId, cancellationToken);
                await leaseClient.ReleaseAsync(cancellationToken: cancellationToken);
            }
            catch (Exception ex) when (ex is not RequestFailedException { Status: 409 or 404 })
            {
                // The release was canceled or failed, so the lease can still be held. Keep its ID,
                // so that a later release can try again instead of leaving the lease until it expires.
                lock (leaseLock)
                {
                    activeLeases.TryAdd(electionGroup, leaseId);
                }

                throw;
            }

            logger.LogInformation("Released leadership for participant {ParticipantId} in group {ElectionGroup}",
                participantId, electionGroup);
        }
        catch (RequestFailedException ex) when (ex.Status == 409 || ex.Status == 404)
        {
            // Lease already released or expired, or the blob (and so its lease) was deleted
            logger.LogDebug("Lease already released for participant {ParticipantId} in group {ElectionGroup}",
                participantId, electionGroup);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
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

        string? leaseId = null;
        try
        {
            await EnsureInitializedAsync(cancellationToken);
            lock (leaseLock)
            {
                if (!activeLeases.TryGetValue(electionGroup, out leaseId))
                {
                    return false;
                }
            }

            BlobClient blobClient = GetBlobClient(electionGroup);
            BlobLeaseClient? leaseClient = blobClient.GetBlobLeaseClient(leaseId);

            // Renew the lease
            await leaseClient.RenewAsync(cancellationToken: cancellationToken);

            // Update blob content with new heartbeat
            Response<BlobDownloadResult>? existingContent = await blobClient.DownloadContentAsync(cancellationToken: cancellationToken);
            LeaderData? existingData = JsonSerializer.Deserialize<LeaderData>(existingContent.Value.Content.ToString());

            if (existingData?.LeaderId != participantId)
                return false;

            existingData.LastHeartbeat = timeProvider.GetUtcNow();
            existingData.Metadata = new Dictionary<string, string>(metadata);

            string json = JsonSerializer.Serialize(existingData);
            byte[] content = Encoding.UTF8.GetBytes(json);

            // If-Match: * makes the write fail if the blob was deleted, instead of creating it again.
            var conditions = new BlobRequestConditions { LeaseId = leaseId, IfMatch = ETag.All };
            await blobClient.UploadAsync(
                new BinaryData(content),
                new BlobUploadOptions { Conditions = conditions },
                cancellationToken);

            logger.LogDebug("Updated heartbeat for leader {ParticipantId} in group {ElectionGroup}",
                participantId, electionGroup);

            return true;
        }
        catch (RequestFailedException ex) when (ex.Status == 409 || ex.Status == 412 || ex.Status == 404)
        {
            // Lease expired or lost, or the blob (and so its lease) was deleted. Remove the lease ID only
            // if it is still the one that this heartbeat used, so that a newer lease of the group is not forgotten.
            lock (leaseLock)
            {
                if (leaseId != null && activeLeases.TryGetValue(electionGroup, out string? currentLeaseId) && currentLeaseId == leaseId)
                    activeLeases.Remove(electionGroup);
            }
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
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

        try
        {
            // A read does not create the container or the blob: a group that nobody joined has no blob,
            // and the download then fails with 404 (BlobNotFound or ContainerNotFound), which means no leader.
            cancellationToken.ThrowIfCancellationRequested();
            BlobClient blobClient = GetBlobClient(electionGroup);

            // One download returns both the content and the lease state, so the two always match.
            Response<BlobDownloadResult>? response = await blobClient.DownloadContentAsync(cancellationToken: cancellationToken);

            // The content stays in the blob after the lease is released or expires, so the
            // content alone does not tell if there is a leader. Only a held lease does.
            // A release clears the content, but an expiry does not: a participant that has just
            // acquired the lease after an expiry is shown with the old content until it writes its own.
            if (!IsLeaseHeld(response.Value.Details.LeaseState))
                return null;

            LeaderData? leaderData = JsonSerializer.Deserialize<LeaderData>(response.Value.Content.ToString());

            // A held lease with no leader in the content: the new leader has acquired the
            // lease but has not written its data yet, or the blob is the empty placeholder.
            if (leaderData == null || string.IsNullOrEmpty(leaderData.LeaderId))
                return null;

            return new LeaderInfo(
                leaderData.LeaderId,
                leaderData.LeadershipAcquiredAt,
                leaderData.LastHeartbeat,
                leaderData.Metadata);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // No blob or no container: nobody has joined the group.
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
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
        LeaderInfo? leader = await GetCurrentLeaderAsync(electionGroup, cancellationToken);
        return leader?.LeaderId == participantId;
    }

    /// <inheritdoc />
    public async Task<bool> HealthCheckAsync(CancellationToken cancellationToken = default)
    {
        if (isDisposed)
            return false;

        try
        {
            await EnsureInitializedAsync(cancellationToken);
            BlobContainerClient? containerClient = blobServiceClient.GetBlobContainerClient(options.ContainerName);
            await containerClient.GetPropertiesAsync(cancellationToken: cancellationToken);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Health check failed for Azure Blob Storage provider");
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
        throw new ObjectDisposedException(nameof(AzureBlobStorageLeaderElectionProvider));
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
                BlobContainerClient? containerClient = blobServiceClient.GetBlobContainerClient(options.ContainerName);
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

    /// <summary>
    /// Returns whether a blob lease in the given state is still held by a participant.
    /// </summary>
    /// <remarks>
    /// <see cref="LeaseState.Leased"/> and <see cref="LeaseState.Breaking"/> count as held. A lease that is
    /// breaking stays locked until its break period ends: no other participant can acquire it, and the
    /// holder can still write with it. <see cref="LeaseState.Available"/>, <see cref="LeaseState.Expired"/>
    /// and <see cref="LeaseState.Broken"/> mean that nobody holds the lease, so there is no leader.
    /// </remarks>
    private static bool IsLeaseHeld(LeaseState? leaseState) =>
        leaseState == LeaseState.Leased || leaseState == LeaseState.Breaking;

    /// <summary>
    /// Replaces the leader data in the blob with empty content before the lease is released, so that
    /// the blob no longer names the old leader. This is best effort: a failure is logged and the lease
    /// is still released.
    /// </summary>
    private async Task ClearLeaderDataAsync(
        BlobClient blobClient,
        string leaseId,
        string electionGroup,
        string participantId,
        CancellationToken cancellationToken)
    {
        try
        {
            // If-Match: * makes the write fail if the blob was deleted, instead of creating it again.
            var conditions = new BlobRequestConditions { LeaseId = leaseId, IfMatch = ETag.All };
            await blobClient.UploadAsync(
                new BinaryData("{}"u8.ToArray()),
                new BlobUploadOptions { Conditions = conditions },
                cancellationToken);
        }
        catch (RequestFailedException ex)
        {
            // The lease is lost or the write failed. The lease state still tells readers that
            // there is no leader once the lease is gone, so go on and release.
            logger.LogDebug("Could not clear the leader data for participant {ParticipantId} in group {ElectionGroup}: {Error}",
                participantId, electionGroup, ex.Message);
        }
    }

    /// <summary>
    /// Returns the client for the blob of an election group. This does not call the service, and so does
    /// not create the blob.
    /// </summary>
    private BlobClient GetBlobClient(string electionGroup) =>
        blobServiceClient.GetBlobContainerClient(options.ContainerName).GetBlobClient($"{electionGroup}.json");

    /// <summary>
    /// Creates the blob of an election group with empty content, so that a lease can be acquired on it.
    /// </summary>
    /// <remarks>
    /// The write is conditional (If-None-Match: *), so it never overwrites a blob that exists, for example
    /// one that a leader holds a lease on. If another participant creates the blob at the same time, the
    /// write fails with 409 or 412, which is ignored: the blob exists, and the lease can be acquired.
    /// </remarks>
    private static async Task CreateBlobIfNotExistsAsync(BlobClient blobClient, CancellationToken cancellationToken)
    {
        try
        {
            await blobClient.UploadAsync(
                new BinaryData("{}"u8.ToArray()),
                new BlobUploadOptions { Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All } },
                cancellationToken);
        }
        catch (RequestFailedException ex) when (ex.Status == 409 || ex.Status == 412)
        {
            // The blob was created by another participant.
        }
    }

    /// <summary>
    /// Internal class to represent leader data stored in blob.
    /// </summary>
    private sealed class LeaderData
    {
        public string LeaderId { get; init; } = string.Empty;
        public DateTimeOffset LeadershipAcquiredAt { get; init; }
        public DateTimeOffset LastHeartbeat { get; set; }
        public Dictionary<string, string> Metadata { get; set; } = new();
    }
}
