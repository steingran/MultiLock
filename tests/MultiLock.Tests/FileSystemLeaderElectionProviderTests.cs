using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiLock.Exceptions;
using MultiLock.FileSystem;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

public class FileSystemLeaderElectionProviderTests : IDisposable
{
    private const string ElectionGroup = "release-test";
    private static readonly Dictionary<string, string> NoMeta = [];

    // Before the group lock, more than one participant won 10-45% of these races, so 100 rounds
    // fail reliably without the lock.
    private const int Rounds = 100;

    private readonly ILoggerFactory loggerFactory;
    private readonly string directoryPath;
    private readonly string leaderFilePath;

    public FileSystemLeaderElectionProviderTests()
    {
        loggerFactory = new LoggerFactory();
        directoryPath = Path.Combine(Path.GetTempPath(), $"ml-test-{Guid.NewGuid():N}");
        leaderFilePath = Path.Combine(directoryPath, $"{ElectionGroup}{new FileSystemLeaderElectionOptions().FileExtension}");
    }

    public void Dispose()
    {
        loggerFactory.Dispose();
        if (Directory.Exists(directoryPath))
            Directory.Delete(directoryPath, true);
    }

    private FileSystemLeaderElectionProvider CreateProvider(ILogger<FileSystemLeaderElectionProvider>? logger = null) =>
        new(Options.Create(new FileSystemLeaderElectionOptions { DirectoryPath = directoryPath }),
            logger ?? loggerFactory.CreateLogger<FileSystemLeaderElectionProvider>());

    [Fact]
    public async Task ReleaseLeadershipAsync_WhenDeleteFailsTwice_ShouldRetryAndDeleteTheFile()
    {
        // Arrange - the first two deletes fail as if another process had the file open
        using FileSystemLeaderElectionProvider leader = CreateProvider();
        (await leader.TryAcquireLeadershipAsync(ElectionGroup, "leader", NoMeta, TimeSpan.FromMinutes(5))).ShouldBeTrue();

        int attempts = 0;
        leader.DeleteFile = path =>
        {
            if (++attempts <= 2)
                throw new IOException("The file is in use.");
            File.Delete(path);
        };

        // Act
        await leader.ReleaseLeadershipAsync(ElectionGroup, "leader");

        // Assert
        attempts.ShouldBe(3);
        File.Exists(leaderFilePath).ShouldBeFalse();
    }

    [Fact]
    public async Task ReleaseLeadershipAsync_WhenDeleteKeepsFailing_ShouldGiveUpAndLogWarning()
    {
        // Arrange - every delete fails
        var logger = new CapturingLogger();
        using FileSystemLeaderElectionProvider leader = CreateProvider(logger);
        (await leader.TryAcquireLeadershipAsync(ElectionGroup, "leader", NoMeta, TimeSpan.FromMinutes(5))).ShouldBeTrue();

        int attempts = 0;
        leader.DeleteFile = _ =>
        {
            attempts++;
            throw new IOException("The file is in use.");
        };

        // Act - the release does not throw
        await leader.ReleaseLeadershipAsync(ElectionGroup, "leader");

        // Assert - the file stays until the lock times out, and the failure is logged as a warning
        attempts.ShouldBe(10);
        File.Exists(leaderFilePath).ShouldBeTrue();
        (await leader.IsLeaderAsync(ElectionGroup, "leader")).ShouldBeTrue();
        logger.Entries.ShouldContain(e => e.Level == LogLevel.Warning && e.Message.Contains("Could not delete leader file"));
    }

    [Fact]
    public async Task ReleaseLeadershipAsync_WhileOtherParticipantsReadTheFile_ShouldDeleteIt()
    {
        // Other participants read the leader file all the time (on every election tick). On
        // Windows, a file that is open for reading cannot be deleted unless the reader allows
        // it, so the release must not depend on no one reading the file at that moment.
        using FileSystemLeaderElectionProvider leader = CreateProvider();
        using FileSystemLeaderElectionProvider reader1 = CreateProvider();
        using FileSystemLeaderElectionProvider reader2 = CreateProvider();
        using var cts = new CancellationTokenSource();

        Task[] readers =
        [
            ReadContinuouslyAsync(reader1, "reader-1", cts.Token),
            ReadContinuouslyAsync(reader2, "reader-2", cts.Token)
        ];

        try
        {
            for (int iteration = 0; iteration < 50; iteration++)
            {
                (await leader.TryAcquireLeadershipAsync(ElectionGroup, "leader", NoMeta, TimeSpan.FromMinutes(5)))
                    .ShouldBeTrue($"iteration {iteration}");

                await leader.ReleaseLeadershipAsync(ElectionGroup, "leader");

                File.Exists(leaderFilePath).ShouldBeFalse($"the leader file should be deleted in iteration {iteration}");
            }
        }
        finally
        {
            await cts.CancelAsync();
            await Task.WhenAll(readers);
        }
    }

    [Fact]
    public async Task ReleaseLeadershipAsync_WhenFileIsBrieflyLockedAgainstDeletion_ShouldRetryAndDeleteIt()
    {
        // Arrange - another process holds the file open without allowing deletion, and closes it soon
        using FileSystemLeaderElectionProvider leader = CreateProvider();
        (await leader.TryAcquireLeadershipAsync(ElectionGroup, "leader", NoMeta, TimeSpan.FromMinutes(5))).ShouldBeTrue();

        var handle = new FileStream(leaderFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Task closeHandle = Task.Delay(100).ContinueWith(_ => handle.Dispose(), TaskScheduler.Default);

        // Act
        await leader.ReleaseLeadershipAsync(ElectionGroup, "leader");
        await closeHandle;

        // Assert
        File.Exists(leaderFilePath).ShouldBeFalse();
    }

    [Fact]
    public async Task ReleaseLeadershipAsync_AfterRelease_ShouldLetAnotherParticipantAcquireAtOnce()
    {
        // Arrange
        using FileSystemLeaderElectionProvider leader = CreateProvider();
        using FileSystemLeaderElectionProvider follower = CreateProvider();
        (await leader.TryAcquireLeadershipAsync(ElectionGroup, "leader", NoMeta, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        (await follower.TryAcquireLeadershipAsync(ElectionGroup, "follower", NoMeta, TimeSpan.FromMinutes(5))).ShouldBeFalse();

        // Act
        await leader.ReleaseLeadershipAsync(ElectionGroup, "leader");

        // Assert - the follower does not have to wait for the lock timeout
        (await follower.TryAcquireLeadershipAsync(ElectionGroup, "follower", NoMeta, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        (await follower.IsLeaderAsync(ElectionGroup, "follower")).ShouldBeTrue();
    }

    [Fact]
    public async Task TryAcquireLeadershipAsync_WhenParticipantsRaceForAFreeGroup_ShouldLetOnlyOneWin()
    {
        // Without a lock around the read-check-write, two participants can both find no leader file,
        // both write it, and both think they are the leader.
        using FileSystemLeaderElectionProvider p0 = CreateProvider();
        using FileSystemLeaderElectionProvider p1 = CreateProvider();
        using FileSystemLeaderElectionProvider p2 = CreateProvider();
        FileSystemLeaderElectionProvider[] participants = [p0, p1, p2];

        for (int round = 0; round < Rounds; round++)
        {
            if (File.Exists(leaderFilePath))
                File.Delete(leaderFilePath);

            bool[] acquired = await RaceAsync(participants.Length, i =>
                participants[i].TryAcquireLeadershipAsync(ElectionGroup, $"participant-{i}", NoMeta, TimeSpan.FromMinutes(5)));

            acquired.Count(a => a).ShouldBe(1, $"exactly one participant should win round {round}");
        }
    }

    [Fact]
    public async Task TryAcquireLeadershipAsync_WhenParticipantsRaceToReplaceAnExpiredLeader_ShouldLetOnlyOneWin()
    {
        using FileSystemLeaderElectionProvider p0 = CreateProvider();
        using FileSystemLeaderElectionProvider p1 = CreateProvider();
        using FileSystemLeaderElectionProvider p2 = CreateProvider();
        FileSystemLeaderElectionProvider[] participants = [p0, p1, p2];

        for (int round = 0; round < Rounds; round++)
        {
            WriteExpiredLeaderFile("old-leader");

            bool[] acquired = await RaceAsync(participants.Length, i =>
                participants[i].TryAcquireLeadershipAsync(ElectionGroup, $"participant-{i}", NoMeta, TimeSpan.FromMinutes(5)));

            acquired.Count(a => a).ShouldBe(1, $"exactly one participant should take over in round {round}");
        }
    }

    [Fact]
    public async Task UpdateHeartbeatAsync_WhileAnotherParticipantTakesOver_ShouldNotLetBothLead()
    {
        // The leader's heartbeat is late, so another participant takes over at the same time as the
        // heartbeat. Either may win, but not both: the heartbeat must not write the old leader's ID
        // back over the new leader's.
        using FileSystemLeaderElectionProvider leader = CreateProvider();
        using FileSystemLeaderElectionProvider challenger = CreateProvider();

        for (int round = 0; round < Rounds; round++)
        {
            WriteExpiredLeaderFile("leader");

            bool[] succeeded = await RaceAsync(2, i => i == 0
                ? leader.UpdateHeartbeatAsync(ElectionGroup, "leader", NoMeta)
                : challenger.TryAcquireLeadershipAsync(ElectionGroup, "challenger", NoMeta, TimeSpan.FromMinutes(5)));

            succeeded.Count(s => s).ShouldBe(1, $"exactly one of the two should lead after round {round}");
        }
    }

    [Fact]
    public async Task ReleaseLeadershipAsync_WhileAnotherParticipantTakesOver_ShouldNotDeleteTheNewLeadersFile()
    {
        using FileSystemLeaderElectionProvider leader = CreateProvider();
        using FileSystemLeaderElectionProvider challenger = CreateProvider();

        for (int round = 0; round < Rounds; round++)
        {
            WriteExpiredLeaderFile("leader");

            bool[] results = await RaceAsync(2, async i =>
            {
                if (i == 1)
                    return await challenger.TryAcquireLeadershipAsync(ElectionGroup, "challenger", NoMeta, TimeSpan.FromMinutes(5));

                await leader.ReleaseLeadershipAsync(ElectionGroup, "leader");
                return false;
            });

            if (results[1])
            {
                (await challenger.IsLeaderAsync(ElectionGroup, "challenger"))
                    .ShouldBeTrue($"the new leader's file should still be there after round {round}");
            }
        }
    }

    [Fact]
    public async Task TryAcquireLeadershipAsync_WhileTheGroupLockIsHeld_ShouldWaitForIt()
    {
        // Arrange - another participant (or process) is in the middle of reading and writing the leader file
        using FileSystemLeaderElectionProvider participant = CreateProvider();
        Directory.CreateDirectory(directoryPath);
        var groupLock = new FileStream(leaderFilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        // Act
        Task<bool> acquire = participant.TryAcquireLeadershipAsync(ElectionGroup, "participant", NoMeta, TimeSpan.FromMinutes(5));
        await Task.Delay(100);
        bool completedWhileLocked = acquire.IsCompleted;
        await groupLock.DisposeAsync();

        // Assert
        completedWhileLocked.ShouldBeFalse("the participant should wait for the group lock");
        (await acquire.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeTrue();
    }

    [Fact]
    public async Task TryAcquireLeadershipAsync_WhenCancelledWhileWaitingForTheGroupLock_ShouldThrow()
    {
        using FileSystemLeaderElectionProvider participant = CreateProvider();
        Directory.CreateDirectory(directoryPath);
        await using var groupLock = new FileStream(leaderFilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var cts = new CancellationTokenSource();

        // The call returns once it is waiting for the group lock, so the cancellation reaches that wait.
        Task<bool> acquire = participant.TryAcquireLeadershipAsync(ElectionGroup, "participant", NoMeta, TimeSpan.FromMinutes(5), cts.Token);
        await cts.CancelAsync();

        LeaderElectionProviderException exception = await Should.ThrowAsync<LeaderElectionProviderException>(acquire);

        exception.InnerException.ShouldBeAssignableTo<OperationCanceledException>();
        File.Exists(leaderFilePath).ShouldBeFalse();
    }

    [Fact]
    public async Task ReleaseLeadershipAsync_WhenTheFileIsGoneOnceTheGroupLockIsFree_ShouldDoNothing()
    {
        // Arrange - the release finds the file, then waits for the group lock while the file is removed
        var logger = new CapturingLogger();
        using FileSystemLeaderElectionProvider leader = CreateProvider(logger);
        (await leader.TryAcquireLeadershipAsync(ElectionGroup, "leader", NoMeta, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        var groupLock = new FileStream(leaderFilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        // Act - the call returns once the release is waiting for the group lock
        Task release = leader.ReleaseLeadershipAsync(ElectionGroup, "leader");
        File.Delete(leaderFilePath);
        await groupLock.DisposeAsync();
        await release.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        File.Exists(leaderFilePath).ShouldBeFalse();
        logger.Entries.ShouldNotContain(e => e.Level >= LogLevel.Warning);
    }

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
    /// Starts <paramref name="count"/> attempts on dedicated threads and releases them at the same time,
    /// so that they reach the leader file together.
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

    private static Task ReadContinuouslyAsync(FileSystemLeaderElectionProvider provider, string participantId, CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await provider.GetCurrentLeaderAsync(ElectionGroup, CancellationToken.None);
                    await provider.IsLeaderAsync(ElectionGroup, participantId, CancellationToken.None);
                }
                catch (LeaderElectionProviderException)
                {
                    // The file can disappear between the existence check and the read.
                }
            }
        }, CancellationToken.None);

    private sealed class CapturingLogger : ILogger<FileSystemLeaderElectionProvider>
    {
        private readonly List<(LogLevel Level, string Message)> entries = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get
            {
                lock (entries)
                {
                    return entries.ToList();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (entries)
            {
                entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}
