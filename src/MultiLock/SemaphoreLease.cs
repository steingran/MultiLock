using Microsoft.Extensions.Logging;

namespace MultiLock;

/// <summary>
/// A slot of the semaphore of one key, acquired through an <see cref="ISemaphoreFactory"/>. The caller owns the
/// slot until it disposes the lease.
/// </summary>
/// <remarks>
/// <para>
/// While the lease exists, it renews the slot in the background every
/// <see cref="SemaphoreFactoryOptions.HeartbeatInterval"/>. Dispose it to release the slot, preferably with
/// <c>await using</c>. A lease that is not disposed keeps its slot until the factory is disposed.
/// </para>
/// <para>
/// A slot is a lease in the store: if this process is paused or cut off for longer than
/// <see cref="SemaphoreFactoryOptions.HeartbeatTimeout"/>, another holder can acquire the key. When the lease
/// finds out that its slot is lost, it cancels <see cref="LostToken"/>. That can be later than the first write
/// of the new holder, so use <see cref="FencingToken"/> to protect writes.
/// </para>
/// </remarks>
public sealed class SemaphoreLease : IAsyncDisposable, IDisposable
{
    private readonly SemaphoreFactory factory;
    private readonly CancellationTokenSource lostSource = new();
    private readonly LeaseLoop renewal;
    private readonly ILogger logger;
    private readonly object releaseGate = new();
    private Task? releaseTask;
    private volatile bool isLost;

    // The start of the last call that renewed the slot (or acquired it). Only the renewal loop writes it, and its
    // ticks never overlap.
    private DateTimeOffset renewedAt;

    internal SemaphoreLease(
        SemaphoreFactory factory,
        string key,
        string semaphoreName,
        string holderId,
        DateTimeOffset acquiredAt,
        long? fencingToken,
        IReadOnlyDictionary<string, string> metadata,
        SemaphoreSlim localPermit,
        TimeProvider timeProvider,
        ILogger logger,
        CancellationToken stoppingToken)
    {
        this.factory = factory;
        Key = key;
        SemaphoreName = semaphoreName;
        HolderId = holderId;
        AcquiredAt = acquiredAt;
        FencingToken = fencingToken;
        Metadata = metadata;
        LocalPermit = localPermit;
        renewedAt = acquiredAt;
        this.logger = logger;
        renewal = new LeaseLoop(timeProvider, RenewTickAsync, logger, stoppingToken);
    }

    /// <summary>
    /// Gets the key that this lease holds.
    /// </summary>
    public string Key { get; }

    /// <summary>
    /// Gets the semaphore name of the key in the store.
    /// </summary>
    public string SemaphoreName { get; }

    /// <summary>
    /// Gets the holder ID of this lease. Each lease has its own holder ID.
    /// </summary>
    public string HolderId { get; }

    /// <summary>
    /// Gets the time when the slot was acquired.
    /// </summary>
    public DateTimeOffset AcquiredAt { get; }

    /// <summary>
    /// Gets the fencing token of this lease, or <see langword="null"/> if the provider cannot supply a token.
    /// </summary>
    /// <remarks>
    /// The token is strictly larger than the token of each earlier acquisition of the same key, by any holder,
    /// and it does not change while heartbeats renew the slot. Send it with each write to the protected
    /// resource, and let the resource refuse a write whose token is smaller than the largest token that it has
    /// stored. See <see cref="IFencingTokenSemaphoreProvider"/>.
    /// </remarks>
    public long? FencingToken { get; }

    /// <summary>
    /// Gets the metadata that is stored with the lease.
    /// </summary>
    public IReadOnlyDictionary<string, string> Metadata { get; }

    /// <summary>
    /// Gets a token that is cancelled when the lease finds out that its slot is lost: the store reports that
    /// the slot is not held, or no heartbeat succeeded for <see cref="SemaphoreFactoryOptions.HeartbeatTimeout"/>.
    /// </summary>
    /// <remarks>
    /// Link it with the token of your work, so that the work stops when the slot is lost. The token is not
    /// cancelled when the lease is disposed. Its callbacks run on a thread pool thread.
    /// </remarks>
    public CancellationToken LostToken => lostSource.Token;

    /// <summary>
    /// Gets a value indicating whether the lease found out that its slot is lost.
    /// </summary>
    public bool IsLost => isLost;

    /// <summary>
    /// Gets a value indicating whether the lease has been disposed.
    /// </summary>
    public bool IsDisposed
    {
        get
        {
            lock (releaseGate)
            {
                return releaseTask != null;
            }
        }
    }

    /// <summary>
    /// The slot of the local gate of the factory that this lease holds.
    /// </summary>
    internal SemaphoreSlim LocalPermit { get; }

    /// <summary>
    /// The loop that renews the slot. Internal so that tests can drive it with a fake clock.
    /// </summary>
    internal LeaseLoop Renewal => renewal;

    /// <summary>
    /// Releases the slot. Disposing a lease more than one time releases the slot one time.
    /// </summary>
    /// <remarks>
    /// The call does not throw when the release fails. The failure is logged, and the slot expires in the store
    /// after <see cref="SemaphoreFactoryOptions.HeartbeatTimeout"/>.
    /// </remarks>
    public ValueTask DisposeAsync()
    {
        lock (releaseGate)
        {
            releaseTask ??= ReleaseCoreAsync();
            return new ValueTask(releaseTask);
        }
    }

    /// <summary>
    /// Releases the slot synchronously.
    /// </summary>
    /// <remarks>
    /// Prefer <see cref="DisposeAsync"/> in async contexts. This synchronous path blocks the calling thread and
    /// should not be used when a synchronization context is active.
    /// </remarks>
    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    internal Task StartRenewalAsync() => renewal.RestartAsync(factory.HeartbeatInterval);

    private async Task ReleaseCoreAsync()
    {
        // Stop the heartbeats first, so that no heartbeat runs at the same time as the release.
        await renewal.DisposeAsync().ConfigureAwait(false);
        await factory.ReleaseLeaseAsync(this).ConfigureAwait(false);
    }

    /// <summary>
    /// One heartbeat. Returns the delay until the next heartbeat, or <see langword="null"/> when the slot is lost.
    /// </summary>
    private async Task<TimeSpan?> RenewTickAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset attemptStartedAt = factory.UtcNow;
        try
        {
            if (await factory.RenewAsync(this, cancellationToken).ConfigureAwait(false))
            {
                renewedAt = attemptStartedAt;
                return factory.HeartbeatInterval;
            }

            MarkLost("the store reports that the slot is not held");
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The lease is released, or the factory is disposed.
            throw;
        }
        catch (Exception ex)
        {
            // The store cannot be reached. The slot is safe until it expires; try again before that.
            TimeSpan remaining = renewedAt + factory.HeartbeatTimeout - factory.UtcNow;
            if (remaining < TimeSpan.FromMilliseconds(1))
            {
                factory.LogRenewalFailed(this, ex, lost: true);
                MarkLost("no heartbeat succeeded within the heartbeat timeout");
                return null;
            }

            factory.LogRenewalFailed(this, ex, lost: false);
            return remaining < factory.HeartbeatInterval ? remaining : factory.HeartbeatInterval;
        }
    }

    private void MarkLost(string reason)
    {
        isLost = true;
        factory.LogLeaseLost(this, reason);

        // Run the callbacks of LostToken on the thread pool, without the execution context of the renewal loop:
        // a callback that disposes the lease must not wait for the heartbeat that called it.
        using (ExecutionContext.SuppressFlow())
            _ = Task.Run(CancelLostToken);
    }

    private void CancelLostToken()
    {
        try
        {
            lostSource.Cancel();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "A callback of the lost token of the lease on {SemaphoreName} threw an exception", SemaphoreName);
        }
    }
}
