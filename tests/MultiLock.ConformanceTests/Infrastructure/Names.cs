namespace MultiLock.ConformanceTests.Infrastructure;

/// <summary>
/// Creates names that no other test uses, so that tests can share one backend without cleaning it.
/// </summary>
internal static class Names
{
    /// <summary>
    /// Creates a unique election group or semaphore name.
    /// </summary>
    /// <param name="purpose">A short word that tells what the name is for, to make failures easier to read.</param>
    /// <returns>A name that is valid for every provider.</returns>
    public static string Unique(string purpose) => $"{purpose}-{Guid.NewGuid():N}";
}
