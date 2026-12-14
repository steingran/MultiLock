namespace MultiLock.ConformanceTests.Infrastructure;

/// <summary>
/// Describes how fast the leases of a provider expire, so that the rules about expiry can run
/// against providers that measure a lease in different ways.
/// </summary>
/// <remarks>
/// Some providers expire a lease after the timeout that the caller passes (SQL Server, PostgreSQL,
/// File System, In-Memory). Others expire it after a duration that is set in their options (Redis,
/// Azure Blob Storage, Consul) or when the session of the client closes (ZooKeeper). Each provider
/// target sets <see cref="Timeout"/> to the value the rules pass to the provider, and
/// <see cref="ExpiryWindow"/> to the longest time after which the backend must free the lease of
/// a holder that stopped sending heartbeats.
/// </remarks>
/// <param name="Timeout">The lock timeout or slot timeout that the rules pass to the provider.</param>
/// <param name="ExpiryWindow">
/// The longest time that a lease can stay held after its holder stopped sending heartbeats.
/// </param>
public sealed record LeaseTiming(TimeSpan Timeout, TimeSpan ExpiryWindow)
{
    /// <summary>
    /// Extra time that the rules allow on top of <see cref="ExpiryWindow"/>, for slow machines
    /// and for the clocks of the test process and the backend to disagree a little.
    /// </summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The timeout that the rules about concurrent acquires pass, in place of <see cref="Timeout"/>.
    /// These rules do not test expiry. On a slow machine a race can take longer than a short
    /// timeout, and then a late contender correctly takes over a lease that has expired, which the
    /// rule would count as a second winner. Providers that ignore the caller's timeout are not
    /// affected.
    /// </summary>
    public static readonly TimeSpan RaceTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The timing of a provider that expires a lease after the timeout that the caller passes.
    /// </summary>
    /// <param name="timeout">The timeout to pass to the provider.</param>
    /// <returns>A timing whose expiry window is the timeout.</returns>
    public static LeaseTiming FromCallerTimeout(TimeSpan timeout) => new(timeout, timeout);
}
