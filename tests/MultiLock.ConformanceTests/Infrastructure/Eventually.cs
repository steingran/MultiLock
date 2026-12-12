namespace MultiLock.ConformanceTests.Infrastructure;

/// <summary>
/// Waits for a condition on a backend that changes over time, such as a lease that expires.
/// </summary>
internal static class Eventually
{
    private static readonly TimeSpan pollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Calls <paramref name="condition"/> until it returns true or <paramref name="timeout"/> passes.
    /// </summary>
    /// <param name="condition">The condition to check.</param>
    /// <param name="timeout">The longest time to wait.</param>
    /// <returns>True if the condition became true in time; otherwise, false.</returns>
    public static async Task<bool> BecomesTrueAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        using var timeoutSource = new CancellationTokenSource(timeout);
        while (true)
        {
            if (await condition())
                return true;

            try
            {
                await Task.Delay(pollInterval, timeoutSource.Token);
            }
            catch (OperationCanceledException)
            {
                return await condition();
            }
        }
    }
}
