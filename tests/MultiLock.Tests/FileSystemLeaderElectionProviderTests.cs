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
    public async Task UpdateHeartbeatAsync_WhenMoveFailsTwice_ShouldRetryAndWriteTheFile()
    {
        // Arrange - the first two moves fail as if another program had the leader file open
        using FileSystemLeaderElectionProvider leader = CreateProvider();
        (await leader.TryAcquireLeadershipAsync(ElectionGroup, "leader", NoMeta, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        DateTimeOffset before = (await leader.GetCurrentLeaderAsync(ElectionGroup))!.LastHeartbeat;

        int attempts = 0;
        leader.MoveFile = (source, destination) =>
        {
            if (++attempts <= 2)
                throw new UnauthorizedAccessException("Access to the path is denied.");
            File.Move(source, destination, overwrite: true);
        };

        // Act
        bool updated = await leader.UpdateHeartbeatAsync(ElectionGroup, "leader", NoMeta);

        // Assert
        updated.ShouldBeTrue();
        attempts.ShouldBe(3);
        (await leader.GetCurrentLeaderAsync(ElectionGroup))!.LastHeartbeat.ShouldBeGreaterThanOrEqualTo(before);
    }

    [Fact]
    public async Task UpdateHeartbeatAsync_WhenMoveKeepsFailing_ShouldThrowAndKeepTheOldFile()
    {
        // Arrange
        using FileSystemLeaderElectionProvider leader = CreateProvider();
        (await leader.TryAcquireLeadershipAsync(ElectionGroup, "leader", NoMeta, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        leader.MoveFile = (_, _) => throw new IOException("The file is in use.");

        // Act & Assert - the leader file is still a complete document that names the leader
        await Should.ThrowAsync<LeaderElectionProviderException>(() => leader.UpdateHeartbeatAsync(ElectionGroup, "leader", NoMeta));
        (await leader.IsLeaderAsync(ElectionGroup, "leader")).ShouldBeTrue();
    }

    [Fact]
    public async Task TryAcquireLeadershipAsync_WhenMoveKeepsFailing_ShouldReturnFalseAndNotBecomeLeader()
    {
        // Arrange
        using FileSystemLeaderElectionProvider participant = CreateProvider();
        participant.MoveFile = (_, _) => throw new IOException("The file is in use.");

        // Act
        bool acquired = await participant.TryAcquireLeadershipAsync(ElectionGroup, "participant", NoMeta, TimeSpan.FromMinutes(5));

        // Assert
        acquired.ShouldBeFalse();
        (await participant.GetCurrentLeaderAsync(ElectionGroup)).ShouldBeNull();
    }

    [Fact]
    public async Task GetCurrentLeaderAsync_WhenOpenIsDeniedTwice_ShouldRetryAndReadTheFile()
    {
        // Arrange - the first two opens fail as on Windows while a deleted file is still open elsewhere
        using FileSystemLeaderElectionProvider leader = CreateProvider();
        (await leader.TryAcquireLeadershipAsync(ElectionGroup, "leader", NoMeta, TimeSpan.FromMinutes(5))).ShouldBeTrue();

        Func<string, FileStream> open = leader.OpenLeaderFile;
        int attempts = 0;
        leader.OpenLeaderFile = path =>
        {
            if (++attempts <= 2)
                throw new UnauthorizedAccessException("Access to the path is denied.");
            return open(path);
        };

        // Act
        LeaderInfo? current = await leader.GetCurrentLeaderAsync(ElectionGroup);

        // Assert
        current?.LeaderId.ShouldBe("leader");
        attempts.ShouldBe(3);
    }

    [Fact]
    public async Task Operations_WhenAnotherParticipantHoldsTheOperationLock_ShouldNotChangeTheLeaderFile()
    {
        // Arrange - another participant is in the middle of an operation and does not finish
        using FileSystemLeaderElectionProvider leader = CreateProvider();
        using FileSystemLeaderElectionProvider other = CreateProvider();
        (await leader.TryAcquireLeadershipAsync(ElectionGroup, "leader", NoMeta, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        leader.OperationLockTimeout = TimeSpan.FromMilliseconds(100);
        other.OperationLockTimeout = TimeSpan.FromMilliseconds(100);
        string before = await File.ReadAllTextAsync(leaderFilePath);

        await using (new FileStream($"{leaderFilePath}.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            // Act & Assert - the expired leadership looks free to the other participant, but it cannot write
            (await other.TryAcquireLeadershipAsync(ElectionGroup, "other", NoMeta, TimeSpan.FromTicks(1))).ShouldBeFalse();
            await Should.ThrowAsync<LeaderElectionProviderException>(() => leader.UpdateHeartbeatAsync(ElectionGroup, "leader", NoMeta));
            await Should.ThrowAsync<LeaderElectionProviderException>(() => leader.ReleaseLeadershipAsync(ElectionGroup, "leader"));
            (await File.ReadAllTextAsync(leaderFilePath)).ShouldBe(before);
        }

        // The lock is free again, so the operations work
        (await leader.UpdateHeartbeatAsync(ElectionGroup, "leader", NoMeta)).ShouldBeTrue();
        await leader.ReleaseLeadershipAsync(ElectionGroup, "leader");
        File.Exists(leaderFilePath).ShouldBeFalse();
    }

    [Fact]
    public async Task TryAcquireLeadershipAsync_WhenTheLeaderFileIsNotValidJson_ShouldReplaceItAndAcquire()
    {
        // Arrange - a damaged leader file must not block the election for all time
        Directory.CreateDirectory(directoryPath);
        await File.WriteAllTextAsync(leaderFilePath, "{ \"LeaderId\": \"brok");
        using FileSystemLeaderElectionProvider participant = CreateProvider();

        // Act
        bool acquired = await participant.TryAcquireLeadershipAsync(ElectionGroup, "participant", NoMeta, TimeSpan.FromMinutes(5));

        // Assert
        acquired.ShouldBeTrue();
        (await participant.GetCurrentLeaderAsync(ElectionGroup))?.LeaderId.ShouldBe("participant");
    }

    [Fact]
    public async Task TryAcquireLeadershipAsync_WhenTheDirectoryDisappearsBeforeTheLock_ShouldReturnFalse()
    {
        // Arrange - the directory is deleted after the provider made sure that it exists
        using FileSystemLeaderElectionProvider participant = CreateProvider();
        participant.OpenLeaderFile = path =>
        {
            Directory.Delete(directoryPath, true);
            throw new FileNotFoundException("The file does not exist.", path);
        };

        // Act
        bool acquired = await participant.TryAcquireLeadershipAsync(ElectionGroup, "participant", NoMeta, TimeSpan.FromMinutes(5));

        // Assert - the missing directory is not taken for a held lock: no wait, and no lock file
        acquired.ShouldBeFalse();
        Directory.Exists(directoryPath).ShouldBeFalse();
    }

    [Fact]
    public async Task TryAcquireLeadershipAsync_WhenTheWriteFailsWithAnUnexpectedError_ShouldThrowProviderException()
    {
        // Arrange - an error that is not a file-in-use error is not retried
        using FileSystemLeaderElectionProvider participant = CreateProvider();
        int attempts = 0;
        participant.MoveFile = (_, _) =>
        {
            attempts++;
            throw new InvalidOperationException("Unexpected.");
        };

        // Act
        LeaderElectionProviderException exception = await Should.ThrowAsync<LeaderElectionProviderException>(
            () => participant.TryAcquireLeadershipAsync(ElectionGroup, "participant", NoMeta, TimeSpan.FromMinutes(5)));

        // Assert
        exception.InnerException.ShouldBeOfType<InvalidOperationException>();
        attempts.ShouldBe(1);
        File.Exists(leaderFilePath).ShouldBeFalse();
    }

    [Fact]
    public async Task ReleaseLeadershipAsync_WhenThereIsNoLeaderFile_ShouldDoNothing()
    {
        // Arrange
        using FileSystemLeaderElectionProvider participant = CreateProvider();

        // Act
        await participant.ReleaseLeadershipAsync(ElectionGroup, "participant");

        // Assert - no lock file is made for a group that has no leader
        File.Exists($"{leaderFilePath}.lock").ShouldBeFalse();
    }

    [Fact]
    public async Task ReleaseLeadershipAsync_WhenTheLeaderFileDisappearsAfterTheExistenceCheck_ShouldNotThrow()
    {
        // Arrange - the file is there for the existence check and gone for the read
        using FileSystemLeaderElectionProvider leader = CreateProvider();
        (await leader.TryAcquireLeadershipAsync(ElectionGroup, "leader", NoMeta, TimeSpan.FromMinutes(5))).ShouldBeTrue();

        int deletes = 0;
        leader.DeleteFile = _ => deletes++;
        leader.OpenLeaderFile = path => throw new FileNotFoundException("The file does not exist.", path);

        // Act
        await leader.ReleaseLeadershipAsync(ElectionGroup, "leader");

        // Assert
        deletes.ShouldBe(0);
    }

    [Fact]
    public async Task ReleaseLeadershipAsync_WhenAnotherParticipantIsTheLeader_ShouldKeepTheLeaderFile()
    {
        // Arrange
        using FileSystemLeaderElectionProvider leader = CreateProvider();
        using FileSystemLeaderElectionProvider other = CreateProvider();
        (await leader.TryAcquireLeadershipAsync(ElectionGroup, "leader", NoMeta, TimeSpan.FromMinutes(5))).ShouldBeTrue();

        // Act
        await other.ReleaseLeadershipAsync(ElectionGroup, "other");

        // Assert
        (await leader.IsLeaderAsync(ElectionGroup, "leader")).ShouldBeTrue();
    }

    [Fact]
    public async Task ReleaseLeadershipAsync_WhenTheLeaderFileCannotBeRead_ShouldNotThrowAndKeepTheFile()
    {
        // Arrange - the read fails as if another program had the file open without sharing it
        using FileSystemLeaderElectionProvider leader = CreateProvider();
        (await leader.TryAcquireLeadershipAsync(ElectionGroup, "leader", NoMeta, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        leader.OpenLeaderFile = _ => throw new IOException("The file is in use.");

        // Act
        await leader.ReleaseLeadershipAsync(ElectionGroup, "leader");

        // Assert
        File.Exists(leaderFilePath).ShouldBeTrue();
    }

    [Fact]
    public async Task UpdateHeartbeatAsync_WhenThereIsNoLeaderFile_ShouldReturnFalse()
    {
        // Arrange
        using FileSystemLeaderElectionProvider participant = CreateProvider();

        // Act
        bool updated = await participant.UpdateHeartbeatAsync(ElectionGroup, "participant", NoMeta);

        // Assert
        updated.ShouldBeFalse();
        File.Exists(leaderFilePath).ShouldBeFalse();
    }

    [Fact]
    public async Task UpdateHeartbeatAsync_WhenAnotherParticipantIsTheLeader_ShouldReturnFalseAndNotChangeTheFile()
    {
        // Arrange
        using FileSystemLeaderElectionProvider leader = CreateProvider();
        using FileSystemLeaderElectionProvider other = CreateProvider();
        (await leader.TryAcquireLeadershipAsync(ElectionGroup, "leader", NoMeta, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        string before = await File.ReadAllTextAsync(leaderFilePath);

        // Act
        bool updated = await other.UpdateHeartbeatAsync(ElectionGroup, "other", NoMeta);

        // Assert
        updated.ShouldBeFalse();
        (await File.ReadAllTextAsync(leaderFilePath)).ShouldBe(before);
    }

    [Fact]
    public async Task UpdateHeartbeatAsync_WhenTheLeaderFileDisappearsAfterTheExistenceCheck_ShouldReturnFalse()
    {
        // Arrange - the file is there for the existence check and gone for the read
        using FileSystemLeaderElectionProvider leader = CreateProvider();
        (await leader.TryAcquireLeadershipAsync(ElectionGroup, "leader", NoMeta, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        string before = await File.ReadAllTextAsync(leaderFilePath);
        leader.OpenLeaderFile = path => throw new FileNotFoundException("The file does not exist.", path);

        // Act
        bool updated = await leader.UpdateHeartbeatAsync(ElectionGroup, "leader", NoMeta);

        // Assert - the participant does not write a leader file that it did not read
        updated.ShouldBeFalse();
        (await File.ReadAllTextAsync(leaderFilePath)).ShouldBe(before);
    }

    [Fact]
    public async Task UpdateHeartbeatAsync_WhenCancelledWhileItWaitsForTheOperationLock_ShouldStopAndNotChangeTheFile()
    {
        // Arrange - another participant holds the operation lock for longer than the caller waits.
        // The lock timeout is the default (10 seconds), so the wait can end only by the cancellation.
        using FileSystemLeaderElectionProvider leader = CreateProvider();
        (await leader.TryAcquireLeadershipAsync(ElectionGroup, "leader", NoMeta, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        string before = await File.ReadAllTextAsync(leaderFilePath);
        using var cts = new CancellationTokenSource();

        await using (new FileStream($"{leaderFilePath}.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            // Act
            Task<bool> heartbeat = leader.UpdateHeartbeatAsync(ElectionGroup, "leader", NoMeta, cts.Token);
            await cts.CancelAsync();
            LeaderElectionProviderException exception = await Should.ThrowAsync<LeaderElectionProviderException>(() => heartbeat);

            // Assert
            exception.InnerException.ShouldBeAssignableTo<OperationCanceledException>();
            (await File.ReadAllTextAsync(leaderFilePath)).ShouldBe(before);
        }
    }

    [Fact]
    public async Task GetCurrentLeaderAsync_WhenTheLeaderFileIsNotValidJson_ShouldThrowProviderException()
    {
        // Arrange
        Directory.CreateDirectory(directoryPath);
        await File.WriteAllTextAsync(leaderFilePath, "{ \"LeaderId\": \"brok");
        using FileSystemLeaderElectionProvider participant = CreateProvider();

        // Act & Assert
        await Should.ThrowAsync<LeaderElectionProviderException>(() => participant.GetCurrentLeaderAsync(ElectionGroup));
        await Should.ThrowAsync<LeaderElectionProviderException>(() => participant.IsLeaderAsync(ElectionGroup, "participant"));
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
