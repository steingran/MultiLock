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
