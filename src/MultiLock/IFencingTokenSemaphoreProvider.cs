namespace MultiLock;

/// <summary>
/// An optional contract for semaphore providers that give a fencing token for each acquired slot.
/// </summary>
/// <remarks>
/// <para>
/// A slot is a lease. If a holder is paused or cut off for longer than the slot timeout, another
/// holder can acquire the slot while the first holder continues to work. A fencing token lets the
/// protected resource refuse the late writes of the first holder: the holder sends the token with
/// each write, and the resource refuses a write whose token is smaller than the largest token it
/// has seen.
/// </para>
/// <para>
/// An implementation must obey these rules:
/// </para>
/// <list type="bullet">
/// <item><description>
/// Each new acquisition of a slot gets a token that is strictly larger than the token of each
/// earlier acquisition of the same semaphore name, for all holders and all processes. The store
/// must keep the counter when the semaphore has no holders.
/// </description></item>
/// <item><description>
/// A call for a holder that holds a slot that has not expired is a renewal. It returns the token
/// of the slot and does not issue a new token. Heartbeats do not change the token. Thus two
/// processes that use the same holder ID get the same token: holder IDs must be unique.
/// </description></item>
/// <item><description>
/// If the provider cannot give a correct token for an acquired slot, it returns
/// <see langword="null"/> as the token. It must not return a timestamp or a number that it
/// cannot guarantee.
/// </description></item>
/// </list>
/// <para>
/// <see cref="SemaphoreService"/> uses this interface when the provider implements it. A provider
/// that implements only <see cref="ISemaphoreProvider"/> continues to work, and the token is then
/// <see langword="null"/>.
/// </para>
/// </remarks>
public interface IFencingTokenSemaphoreProvider : ISemaphoreProvider
{
    /// <summary>
    /// Attempts to acquire a slot in the semaphore and returns the fencing token of the slot.
    /// </summary>
    /// <param name="semaphoreName">The name of the semaphore.</param>
    /// <param name="holderId">The unique identifier of the holder attempting to acquire.</param>
    /// <param name="maxCount">The maximum number of concurrent holders allowed.</param>
    /// <param name="metadata">Optional metadata associated with this holder.</param>
    /// <param name="slotTimeout">The duration after which the slot expires if not renewed.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>
    /// A result that tells whether the slot was acquired and, if the provider can supply it, the
    /// fencing token of the slot.
    /// </returns>
    Task<SemaphoreAcquireResult> TryAcquireWithFencingTokenAsync(
        string semaphoreName,
        string holderId,
        int maxCount,
        IReadOnlyDictionary<string, string> metadata,
        TimeSpan slotTimeout,
        CancellationToken cancellationToken = default);
}
