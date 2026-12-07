using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiLock.FileSystem;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

/// <summary>
/// Tests that many participants that share one directory never elect more than one leader, and
/// that the leader file is always a complete JSON document (issue #209).
/// </summary>
public class FileSystemLeaderElectionConcurrencyTests : IDisposable
{
    private const string ElectionGroup = "race-test";
    private static readonly Dictionary<string, string> NoMeta = [];
    private static readonly TimeSpan LongTimeout = TimeSpan.FromMinutes(5);

    private readonly ILoggerFactory loggerFactory;
    private readonly string directoryPath;
    private readonly string leaderFilePath;

    public FileSystemLeaderElectionConcurrencyTests()
    {
        loggerFactory = new LoggerFactory();
        directoryPath = Path.Combine(Path.GetTempPath(), $"ml-race-{Guid.NewGuid():N}");
        leaderFilePath = Path.Combine(directoryPath, $"{ElectionGroup}{new FileSystemLeaderElectionOptions().FileExtension}");
    }

    public void Dispose()
    {
        loggerFactory.Dispose();
        if (Directory.Exists(directoryPath))
            Directory.Delete(directoryPath, true);
    }

    private FileSystemLeaderElectionProvider CreateProvider() =>
        new(Options.Create(new FileSystemLeaderElectionOptions { DirectoryPath = directoryPath }),
            loggerFactory.CreateLogger<FileSystemLeaderElectionProvider>());

    [Fact]
    public async Task TryAcquireLeadershipAsync_WhenManyParticipantsStartTogether_ShouldElectExactlyOneLeader()
    {
        // Arrange
        const int participantCount = 8;
        const int rounds = 50;
        FileSystemLeaderElectionProvider[] providers = Enumerable.Range(0, participantCount).Select(_ => CreateProvider()).ToArray();

        try
        {
            for (int round = 0; round < rounds; round++)
            {
                // Act - all participants try to take the free leadership at the same moment
                using var start = new Barrier(participantCount);
                Task<bool>[] attempts = providers
                    .Select((provider, index) => Task.Factory.StartNew(() =>
                    {
                        start.SignalAndWait();
                        return provider.TryAcquireLeadershipAsync(ElectionGroup, $"participant-{index}", NoMeta, LongTimeout);
                    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap())
                    .ToArray();

                bool[] results = await Task.WhenAll(attempts);

                // Assert - one winner, and the file names that winner
                int[] winners = results.Select((won, index) => (won, index)).Where(x => x.won).Select(x => x.index).ToArray();
                winners.Length.ShouldBe(1, $"round {round}: participants [{string.Join(", ", winners)}] all acquired leadership");

                string winnerId = $"participant-{winners[0]}";
                LeaderFileContent? content = JsonSerializer.Deserialize<LeaderFileContent>(await File.ReadAllTextAsync(leaderFilePath));
                content.ShouldNotBeNull();
                content.LeaderId.ShouldBe(winnerId, $"round {round}");

                await providers[winners[0]].ReleaseLeadershipAsync(ElectionGroup, winnerId);
                File.Exists(leaderFilePath).ShouldBeFalse($"round {round}");
            }
        }
        finally
        {
            foreach (FileSystemLeaderElectionProvider provider in providers)
                provider.Dispose();
        }
    }

    [Fact]
    public async Task UpdateHeartbeatAsync_WhileOthersTryToAcquireAndRead_ShouldKeepOneLeaderAndACompleteFile()
    {
        // Arrange - one leader that sends heartbeats without pause, challengers that try to take
        // the leadership without pause, and observers that read the file without pause
        const int challengerCount = 4;
        const int observerCount = 2;
        TimeSpan duration = TimeSpan.FromSeconds(2);

        using FileSystemLeaderElectionProvider leader = CreateProvider();
        (await leader.TryAcquireLeadershipAsync(ElectionGroup, "leader", NoMeta, LongTimeout)).ShouldBeTrue();

        var problems = new ConcurrentQueue<string>();
        long heartbeats = 0;
        long acquireAttempts = 0;
        long reads = 0;
        using var cts = new CancellationTokenSource();
        CancellationToken stop = cts.Token;

        Task heartbeatTask = RunAsync(async () =>
        {
            if (!await leader.UpdateHeartbeatAsync(ElectionGroup, "leader", NoMeta))
                problems.Enqueue("the leader lost the leadership: heartbeat returned false");
            Interlocked.Increment(ref heartbeats);
        }, "heartbeat");

        var tasks = new List<Task> { heartbeatTask };

        for (int i = 0; i < challengerCount; i++)
        {
            string challengerId = $"challenger-{i}";
            FileSystemLeaderElectionProvider challenger = CreateProvider();
            tasks.Add(RunAsync(async () =>
            {
                if (await challenger.TryAcquireLeadershipAsync(ElectionGroup, challengerId, NoMeta, LongTimeout))
                    problems.Enqueue($"{challengerId} acquired the leadership while the leader was alive");
                Interlocked.Increment(ref acquireAttempts);
            }, challengerId).ContinueWith(_ => challenger.Dispose(), TaskScheduler.Default));
        }

        for (int i = 0; i < observerCount; i++)
        {
            string observerId = $"observer-{i}";
            FileSystemLeaderElectionProvider observer = CreateProvider();
            tasks.Add(RunAsync(async () =>
            {
                LeaderInfo? current = await observer.GetCurrentLeaderAsync(ElectionGroup);
                if (current?.LeaderId != "leader")
                    problems.Enqueue($"{observerId} saw leader '{current?.LeaderId ?? "(none)"}'");
                if (!await observer.IsLeaderAsync(ElectionGroup, "leader"))
                    problems.Enqueue($"{observerId} saw that the leader was not the leader");
                Interlocked.Increment(ref reads);
            }, observerId).ContinueWith(_ => observer.Dispose(), TaskScheduler.Default));
        }

        // Act
        await Task.Delay(duration);
        await cts.CancelAsync();
        await Task.WhenAll(tasks);

        // Assert
        problems.Distinct().Take(10).ShouldBeEmpty();
        Interlocked.Read(ref heartbeats).ShouldBeGreaterThan(0);
        Interlocked.Read(ref acquireAttempts).ShouldBeGreaterThan(0);
        Interlocked.Read(ref reads).ShouldBeGreaterThan(0);
        (await leader.IsLeaderAsync(ElectionGroup, "leader")).ShouldBeTrue();

        Task RunAsync(Func<Task> action, string name) =>
            Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        await action();
                    }
                    catch (Exception ex)
                    {
                        problems.Enqueue($"{name} threw {ex.GetType().Name}: {(ex.InnerException ?? ex).Message}");
                    }
                }
            }, CancellationToken.None);
    }

    [Fact]
    public async Task TryAcquireLeadershipAsync_WhenALockFileIsLeftFromACrashedProcess_ShouldStillAcquire()
    {
        // Arrange - a process that stops in the middle of an operation leaves its lock file and
        // its temporary file in the directory, but no open handle
        Directory.CreateDirectory(directoryPath);
        await File.WriteAllTextAsync($"{leaderFilePath}.lock", string.Empty);
        await File.WriteAllTextAsync($"{leaderFilePath}.tmp", "{ \"LeaderId\": \"cras");
        using FileSystemLeaderElectionProvider provider = CreateProvider();

        // Act
        bool acquired = await provider.TryAcquireLeadershipAsync(ElectionGroup, "participant", NoMeta, LongTimeout);

        // Assert
        acquired.ShouldBeTrue();
        (await provider.UpdateHeartbeatAsync(ElectionGroup, "participant", NoMeta)).ShouldBeTrue();
        (await provider.GetCurrentLeaderAsync(ElectionGroup))?.LeaderId.ShouldBe("participant");
    }

    [Fact]
    public async Task TryAcquireLeadershipAsync_WhenParticipantsRaceToReplaceAnExpiredLeader_ShouldLetOnlyOneWin()
    {
        // Arrange
        using FileSystemLeaderElectionProvider p0 = CreateProvider();
        using FileSystemLeaderElectionProvider p1 = CreateProvider();
        using FileSystemLeaderElectionProvider p2 = CreateProvider();
        FileSystemLeaderElectionProvider[] participants = [p0, p1, p2];

        for (int round = 0; round < TakeoverRounds; round++)
        {
            WriteExpiredLeaderFile("old-leader");

            // Act
            bool[] acquired = await RaceAsync(participants.Length, i =>
                participants[i].TryAcquireLeadershipAsync(ElectionGroup, $"participant-{i}", NoMeta, LongTimeout));

            // Assert
            acquired.Count(a => a).ShouldBe(1, $"exactly one participant should take over in round {round}");
        }
    }

    [Fact]
    public async Task UpdateHeartbeatAsync_WhileAnotherParticipantTakesOver_ShouldNotLetBothLead()
    {
        // Arrange - the heartbeat of the leader is late, so another participant takes over at the
        // same time as the heartbeat. One of the two may win, but not both: the heartbeat must not
        // write the ID of the old leader over the ID of the new leader.
        using FileSystemLeaderElectionProvider leader = CreateProvider();
        using FileSystemLeaderElectionProvider challenger = CreateProvider();

        for (int round = 0; round < TakeoverRounds; round++)
        {
            WriteExpiredLeaderFile("leader");

            // Act
            bool[] succeeded = await RaceAsync(2, i => i == 0
                ? leader.UpdateHeartbeatAsync(ElectionGroup, "leader", NoMeta)
                : challenger.TryAcquireLeadershipAsync(ElectionGroup, "challenger", NoMeta, LongTimeout));

            // Assert
            succeeded.Count(s => s).ShouldBe(1, $"exactly one of the two should lead after round {round}");
            string expectedLeader = succeeded[0] ? "leader" : "challenger";
            (await leader.GetCurrentLeaderAsync(ElectionGroup))?.LeaderId.ShouldBe(expectedLeader, $"round {round}");
        }
    }

    [Fact]
    public async Task ReleaseLeadershipAsync_WhileAnotherParticipantTakesOver_ShouldNotDeleteTheFileOfTheNewLeader()
    {
        // Arrange
        using FileSystemLeaderElectionProvider leader = CreateProvider();
        using FileSystemLeaderElectionProvider challenger = CreateProvider();

        for (int round = 0; round < TakeoverRounds; round++)
        {
            WriteExpiredLeaderFile("leader");

            // Act - the old leader releases at the same time as the challenger takes over
            bool[] results = await RaceAsync(2, async i =>
            {
                if (i == 1)
                    return await challenger.TryAcquireLeadershipAsync(ElectionGroup, "challenger", NoMeta, LongTimeout);

                await leader.ReleaseLeadershipAsync(ElectionGroup, "leader");
                return false;
            });

            // Assert - the challenger takes over in each order, and its file must stay
            results[1].ShouldBeTrue($"the challenger should take over in round {round}");
            (await challenger.IsLeaderAsync(ElectionGroup, "challenger"))
                .ShouldBeTrue($"the file of the new leader should still be there after round {round}");
        }
    }

    private const int TakeoverRounds = 100;

    private void WriteExpiredLeaderFile(string leaderId)
    {
        Directory.CreateDirectory(directoryPath);
        DateTimeOffset longAgo = DateTimeOffset.UtcNow.AddHours(-1);
        File.WriteAllText(leaderFilePath, JsonSerializer.Serialize(new LeaderFileContent
        {
            LeaderId = leaderId,
            LeadershipAcquiredAt = longAgo,
            LastHeartbeat = longAgo
        }));
    }

    /// <summary>
    /// Starts <paramref name="count"/> attempts on their own threads and lets them go at the same
    /// moment, so that they reach the leader file together.
    /// </summary>
    private static async Task<bool[]> RaceAsync(int count, Func<int, Task<bool>> attempt)
    {
        using var barrier = new Barrier(count);
        Task<bool>[] attempts = Enumerable.Range(0, count)
            .Select(i => Task.Factory.StartNew(
                () =>
                {
                    barrier.SignalAndWait();
                    return attempt(i);
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap())
            .ToArray();
        return await Task.WhenAll(attempts);
    }

    [Fact]
    public async Task GetCurrentLeaderAsync_WhileLeadershipIsAcquiredAndReleased_ShouldNeverThrow()
    {
        // Arrange - the leader file appears and disappears all the time
        using FileSystemLeaderElectionProvider leader = CreateProvider();
        using FileSystemLeaderElectionProvider observer = CreateProvider();
        using var cts = new CancellationTokenSource();
        CancellationToken stop = cts.Token;
        long reads = 0;

        Task<Exception?> observerTask = Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    LeaderInfo? current = await observer.GetCurrentLeaderAsync(ElectionGroup);
                    (current?.LeaderId ?? "leader").ShouldBe("leader");
                    await observer.IsLeaderAsync(ElectionGroup, "leader");
                    Interlocked.Increment(ref reads);
                }

                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }, CancellationToken.None);

        // Act
        for (int iteration = 0; iteration < 100; iteration++)
        {
            (await leader.TryAcquireLeadershipAsync(ElectionGroup, "leader", NoMeta, LongTimeout)).ShouldBeTrue($"iteration {iteration}");
            await leader.ReleaseLeadershipAsync(ElectionGroup, "leader");
        }

        await cts.CancelAsync();
        Exception? failure = await observerTask;

        // Assert
        failure.ShouldBeNull();
        Interlocked.Read(ref reads).ShouldBeGreaterThan(0);
    }
}
