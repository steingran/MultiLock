using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

/// <summary>
/// Tests that the wait methods do not miss a leadership change that happens while they check
/// the current state (issue #165).
/// </summary>
public class WaitForLeaderRaceTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task WaitForLeaderAsync_WhenLeaderIsElectedDuringInitialCheck_ShouldReturnLeader()
    {
        var provider = new RacingProvider();
        await using LeaderElectionService service = CreateService(provider);

        // A probe subscriber shows when the broadcast loop has delivered the "became leader" event.
        using var probeCts = new CancellationTokenSource();
        var probeRegistered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probeSawLeader = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task probe = Task.Run(async () =>
        {
            await foreach (LeadershipChangedEventArgs e in service.GetLeadershipChangesAsyncCore(probeCts.Token, probeRegistered))
            {
                if (e.BecameLeader)
                {
                    probeSawLeader.TrySetResult();
                    return;
                }
            }
        });
        await probeRegistered.Task.WaitAsync(Timeout);

        // The first GetCurrentLeaderAsync call is the initial check in WaitForLeaderAsync. While it runs,
        // this instance becomes leader and the event is broadcast. The call then returns the stale
        // result "no leader". Later calls return the real leader.
        provider.OnNextGetCurrentLeader = async () =>
        {
            (await service.TryAcquireLeadershipAsync()).ShouldBeTrue();
            await probeSawLeader.Task.WaitAsync(Timeout);
        };

        using var waitCts = new CancellationTokenSource();
        try
        {
            LeaderInfo leader = await service.WaitForLeaderAsync(waitCts.Token).WaitAsync(Timeout);

            leader.LeaderId.ShouldBe(service.ParticipantId);
        }
        finally
        {
            await waitCts.CancelAsync();
            await probeCts.CancelAsync();
            await Should.NotThrowAsync(() => probe.WaitAsync(Timeout));
        }
    }

    [Fact]
    public async Task WaitForLeadershipAsync_WhenAlreadyLeader_ShouldReturnImmediately()
    {
        var provider = new RacingProvider();
        await using LeaderElectionService service = CreateService(provider);
        (await service.TryAcquireLeadershipAsync()).ShouldBeTrue();

        await service.WaitForLeadershipAsync().WaitAsync(Timeout);
    }

    [Fact]
    public async Task WaitForLeadershipAsync_WhenLeadershipIsAcquiredLater_ShouldReturn()
    {
        var provider = new RacingProvider();
        await using LeaderElectionService service = CreateService(provider);

        Task wait = service.WaitForLeadershipAsync();
        wait.IsCompleted.ShouldBeFalse();

        (await service.TryAcquireLeadershipAsync()).ShouldBeTrue();

        await wait.WaitAsync(Timeout);
    }

    private static LeaderElectionService CreateService(ILeaderElectionProvider provider)
    {
        // Long intervals, so timer callbacks do not raise other events during the test.
        var options = new LeaderElectionOptions
        {
            ElectionGroup = "wait-race",
            HeartbeatInterval = TimeSpan.FromMinutes(5),
            HeartbeatTimeout = TimeSpan.FromMinutes(15),
            ElectionInterval = TimeSpan.FromMinutes(5),
            AutoStart = false
        };

        return new LeaderElectionService(
            provider,
            Options.Create(options),
            NullLogger<LeaderElectionService>.Instance);
    }

    /// <summary>
    /// A provider that always grants leadership. It can run a callback once, inside the next
    /// <see cref="GetCurrentLeaderAsync"/> call, and then return a stale "no leader" result.
    /// </summary>
    private sealed class RacingProvider : ILeaderElectionProvider
    {
        private Func<Task>? onNextGetCurrentLeader;
        private volatile LeaderInfo? leader;

        public Func<Task>? OnNextGetCurrentLeader
        {
            set => Volatile.Write(ref onNextGetCurrentLeader, value);
        }

        public Task<bool> TryAcquireLeadershipAsync(
            string electionGroup,
            string participantId,
            IReadOnlyDictionary<string, string> metadata,
            TimeSpan lockTimeout,
            CancellationToken cancellationToken = default)
        {
            leader = new LeaderInfo(participantId, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, metadata);
            return Task.FromResult(true);
        }

        public Task ReleaseLeadershipAsync(
            string electionGroup,
            string participantId,
            CancellationToken cancellationToken = default)
        {
            leader = null;
            return Task.CompletedTask;
        }

        public Task<bool> UpdateHeartbeatAsync(
            string electionGroup,
            string participantId,
            IReadOnlyDictionary<string, string> metadata,
            CancellationToken cancellationToken = default) => Task.FromResult(true);

        public async Task<LeaderInfo?> GetCurrentLeaderAsync(
            string electionGroup,
            CancellationToken cancellationToken = default)
        {
            Func<Task>? callback = Interlocked.Exchange(ref onNextGetCurrentLeader, null);
            if (callback == null)
                return leader;

            // Read the state before the callback runs, so the result is stale when the method returns.
            LeaderInfo? staleLeader = leader;
            await callback();
            return staleLeader;
        }

        public Task<bool> IsLeaderAsync(
            string electionGroup,
            string participantId,
            CancellationToken cancellationToken = default) => Task.FromResult(leader?.LeaderId == participantId);

        public Task<bool> HealthCheckAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

        public void Dispose()
        {
        }
    }
}
