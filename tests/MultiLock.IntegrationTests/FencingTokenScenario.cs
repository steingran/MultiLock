using Shouldly;

namespace MultiLock.IntegrationTests;

/// <summary>
/// The fencing token checks that each provider must pass against its real store.
/// </summary>
internal static class FencingTokenScenario
{
    private static readonly TimeSpan slotTimeout = TimeSpan.FromMinutes(5);
    private static readonly Dictionary<string, string> metadata = new() { { "test", "fencing" } };

    /// <summary>
    /// Acquires and releases a semaphore with <c>maxCount</c> = 1 several times, in turns through
    /// two provider instances (two processes), and checks that each acquisition gets a larger
    /// token and that renewals and heartbeats keep the token.
    /// </summary>
    /// <param name="first">The provider instance for the acquisitions with an even number.</param>
    /// <param name="second">The provider instance for the acquisitions with an odd number.</param>
    /// <param name="semaphoreName">The name of the semaphore.</param>
    /// <param name="reuseHolderIds">
    /// True to use the same two holder IDs for all acquisitions, so that a holder that comes back
    /// must get a new token. False to use a new holder ID for each acquisition (Consul refuses a
    /// holder key for the lock delay after its session was destroyed).
    /// </param>
    /// <param name="holdersReportTokens">Whether <c>GetHoldersAsync</c> of the provider reports tokens.</param>
    public static async Task ShouldIssueIncreasingTokensAsync(
        IFencingTokenSemaphoreProvider first,
        IFencingTokenSemaphoreProvider second,
        string semaphoreName,
        bool reuseHolderIds = true,
        bool holdersReportTokens = true)
    {
        const int acquisitions = 6;
        long previousToken = long.MinValue;

        for (int i = 0; i < acquisitions; i++)
        {
            IFencingTokenSemaphoreProvider provider = i % 2 == 0 ? first : second;
            IFencingTokenSemaphoreProvider otherProvider = i % 2 == 0 ? second : first;
            string holderId = reuseHolderIds ? $"holder-{i % 2}" : $"holder-{i}";

            // A new acquisition gets a token that is larger than all tokens before it.
            SemaphoreAcquireResult acquired = await provider.TryAcquireWithFencingTokenAsync(
                semaphoreName, holderId, 1, metadata, slotTimeout);
            acquired.Acquired.ShouldBeTrue($"acquisition {i} by {holderId} should succeed");
            long token = acquired.FencingToken.ShouldNotBeNull($"acquisition {i} should have a fencing token");
            token.ShouldBeGreaterThan(previousToken, $"the token of acquisition {i} must be larger than the token before it");

            // A holder that does not get the slot gets no token, and it does not use one.
            SemaphoreAcquireResult refused = await otherProvider.TryAcquireWithFencingTokenAsync(
                semaphoreName, "refused-holder", 1, metadata, slotTimeout);
            refused.Acquired.ShouldBeFalse();
            refused.FencingToken.ShouldBeNull();

            // A renewal and a heartbeat keep the token of the acquisition.
            SemaphoreAcquireResult renewed = await provider.TryAcquireWithFencingTokenAsync(
                semaphoreName, holderId, 1, metadata, slotTimeout);
            renewed.ShouldBe(SemaphoreAcquireResult.Success(token));

            (await provider.UpdateHeartbeatAsync(semaphoreName, holderId, metadata)).ShouldBeTrue();

            SemaphoreAcquireResult renewedAfterHeartbeat = await provider.TryAcquireWithFencingTokenAsync(
                semaphoreName, holderId, 1, metadata, slotTimeout);
            renewedAfterHeartbeat.ShouldBe(SemaphoreAcquireResult.Success(token));

            // The method of ISemaphoreProvider continues to work and is also a renewal.
            (await provider.TryAcquireAsync(semaphoreName, holderId, 1, metadata, slotTimeout)).ShouldBeTrue();

            if (holdersReportTokens)
            {
                IReadOnlyList<SemaphoreHolder> holders = await provider.GetHoldersAsync(semaphoreName);
                holders.ShouldHaveSingleItem().FencingToken.ShouldBe(token);
            }

            await provider.ReleaseAsync(semaphoreName, holderId);
            previousToken = token;
        }
    }
}
