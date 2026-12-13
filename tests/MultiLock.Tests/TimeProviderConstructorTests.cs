using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MultiLock.AzureBlobStorage;
using MultiLock.Consul;
using MultiLock.FileSystem;
using MultiLock.InMemory;
using MultiLock.Redis;
using MultiLock.ZooKeeper;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

/// <summary>
/// Tests that every constructor that takes a <see cref="TimeProvider"/> refuses a null clock. None of these
/// constructors connects to a backend, so no live backend is required.
/// </summary>
public class TimeProviderConstructorTests
{
    private const string AzureConnectionString = "UseDevelopmentStorage=true";

    public static TheoryData<string, Action> ConstructorsWithNullClock => new()
    {
        { nameof(LeaderElectionService), () => _ = new LeaderElectionService(
            new InMemoryLeaderElectionProvider(NullLogger<InMemoryLeaderElectionProvider>.Instance),
            Options.Create(new LeaderElectionOptions()), NullLogger<LeaderElectionService>.Instance, null!) },
        { nameof(SemaphoreService), () => _ = new SemaphoreService(
            new InMemorySemaphoreProvider(NullLogger<InMemorySemaphoreProvider>.Instance),
            Options.Create(new SemaphoreOptions { SemaphoreName = "s", MaxCount = 1 }),
            NullLogger<SemaphoreService>.Instance, null!) },
        { nameof(InMemoryLeaderElectionProvider), () => _ = new InMemoryLeaderElectionProvider(
            NullLogger<InMemoryLeaderElectionProvider>.Instance, null!) },
        { nameof(InMemorySemaphoreProvider), () => _ = new InMemorySemaphoreProvider(
            NullLogger<InMemorySemaphoreProvider>.Instance, null!) },
        { nameof(FileSystemLeaderElectionProvider), () => _ = new FileSystemLeaderElectionProvider(
            Options.Create(new FileSystemLeaderElectionOptions()), NullLogger<FileSystemLeaderElectionProvider>.Instance, null!) },
        { nameof(FileSystemSemaphoreProvider), () => _ = new FileSystemSemaphoreProvider(
            Options.Create(new FileSystemSemaphoreOptions()), NullLogger<FileSystemSemaphoreProvider>.Instance, null!) },
        { nameof(AzureBlobStorageLeaderElectionProvider), () => _ = new AzureBlobStorageLeaderElectionProvider(
            Options.Create(new AzureBlobStorageLeaderElectionOptions { ConnectionString = AzureConnectionString }),
            NullLogger<AzureBlobStorageLeaderElectionProvider>.Instance, null!) },
        { nameof(AzureBlobStorageSemaphoreProvider), () => _ = new AzureBlobStorageSemaphoreProvider(
            Options.Create(new AzureBlobStorageSemaphoreOptions { ConnectionString = AzureConnectionString }),
            NullLogger<AzureBlobStorageSemaphoreProvider>.Instance, null!) },
        { nameof(ConsulLeaderElectionProvider), () => _ = new ConsulLeaderElectionProvider(
            Options.Create(new ConsulLeaderElectionOptions()), NullLogger<ConsulLeaderElectionProvider>.Instance, null!) },
        { nameof(ConsulSemaphoreProvider), () => _ = new ConsulSemaphoreProvider(
            Options.Create(new ConsulSemaphoreOptions()), NullLogger<ConsulSemaphoreProvider>.Instance, null!) },
        { nameof(RedisLeaderElectionProvider), () => _ = new RedisLeaderElectionProvider(
            Options.Create(new RedisLeaderElectionOptions()), NullLogger<RedisLeaderElectionProvider>.Instance, null!) },
        { nameof(RedisSemaphoreProvider), () => _ = new RedisSemaphoreProvider(
            Options.Create(new RedisSemaphoreOptions()), NullLogger<RedisSemaphoreProvider>.Instance, null!) },
        { nameof(ZooKeeperLeaderElectionProvider), () => _ = new ZooKeeperLeaderElectionProvider(
            Options.Create(new ZooKeeperLeaderElectionOptions()), NullLogger<ZooKeeperLeaderElectionProvider>.Instance, null!) },
        { nameof(ZooKeeperSemaphoreProvider), () => _ = new ZooKeeperSemaphoreProvider(
            Options.Create(new ZooKeeperSemaphoreOptions()), NullLogger<ZooKeeperSemaphoreProvider>.Instance, null!) },
    };

    [Theory]
    [MemberData(nameof(ConstructorsWithNullClock))]
    public void Constructor_WithNullTimeProvider_ThrowsArgumentNullException(string type, Action construct)
    {
        Should.Throw<ArgumentNullException>(construct, type).ParamName.ShouldBe("timeProvider");
    }

    [Theory]
    [InlineData("timeProvider")]
    [InlineData("tick")]
    [InlineData("logger")]
    public void LeaseLoop_WithNullArgument_ThrowsArgumentNullException(string parameter)
    {
        TimeProvider? clock = parameter == "timeProvider" ? null : TimeProvider.System;
        Func<CancellationToken, Task<TimeSpan?>>? tick = parameter == "tick" ? null : _ => Task.FromResult<TimeSpan?>(null);
        Microsoft.Extensions.Logging.ILogger? logger = parameter == "logger" ? null : NullLogger.Instance;

        Should.Throw<ArgumentNullException>(() => new LeaseLoop(clock!, tick!, logger!)).ParamName.ShouldBe(parameter);
    }
}
