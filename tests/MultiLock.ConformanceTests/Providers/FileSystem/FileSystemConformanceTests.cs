using Microsoft.Extensions.Options;
using MultiLock.ConformanceTests.Infrastructure;
using MultiLock.ConformanceTests.Rules;
using MultiLock.FileSystem;

namespace MultiLock.ConformanceTests.Providers.FileSystem;

// The File System provider needs no container: every instance shares one temporary directory.

public sealed class FileSystemLeaderElectionConformanceTests : LeaderElectionConformanceTests
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "multilock-conformance", Guid.NewGuid().ToString("N"));

    protected override LeaseTiming Timing { get; } = LeaseTiming.FromCallerTimeout(TimeSpan.FromSeconds(2));

    protected override ILeaderElectionProvider CreateProvider() =>
        new FileSystemLeaderElectionProvider(
            Options.Create(new FileSystemLeaderElectionOptions { DirectoryPath = directory }),
            TestLogging.For<FileSystemLeaderElectionProvider>());

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        TryDeleteDirectory(directory);
    }

    internal static void TryDeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

public sealed class FileSystemSemaphoreConformanceTests : FencingTokenSemaphoreConformanceTests
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "multilock-conformance", Guid.NewGuid().ToString("N"));

    protected override LeaseTiming Timing { get; } = LeaseTiming.FromCallerTimeout(TimeSpan.FromSeconds(2));

    protected override IFencingTokenSemaphoreProvider CreateProvider() =>
        new FileSystemSemaphoreProvider(
            Options.Create(new FileSystemSemaphoreOptions { DirectoryPath = directory }),
            TestLogging.For<FileSystemSemaphoreProvider>());

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        FileSystemLeaderElectionConformanceTests.TryDeleteDirectory(directory);
    }
}
