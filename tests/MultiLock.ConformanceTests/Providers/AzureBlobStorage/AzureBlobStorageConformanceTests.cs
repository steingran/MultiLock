using Microsoft.Extensions.Options;
using MultiLock.AzureBlobStorage;
using MultiLock.ConformanceTests.Infrastructure;
using MultiLock.ConformanceTests.Rules;
using Testcontainers.Azurite;
using Xunit;

namespace MultiLock.ConformanceTests.Providers.AzureBlobStorage;

/// <summary>
/// Starts one Azurite emulator for all Azure Blob Storage conformance tests.
/// </summary>
public sealed class AzureBlobStorageBackend : IAsyncLifetime
{
    public const string Collection = "Azure Blob Storage conformance";

    private readonly AzuriteContainer container = new AzuriteBuilder("mcr.microsoft.com/azure-storage/azurite:latest")
        .WithInMemoryPersistence()
        // The Azure SDK can be newer than the emulator.
        .WithCommand("--skipApiVersionCheck")
        .Build();

    public string ConnectionString => container.GetConnectionString();

    public Task InitializeAsync() => container.StartAsync();

    public Task DisposeAsync() => container.DisposeAsync().AsTask();
}

[CollectionDefinition(AzureBlobStorageBackend.Collection)]
public sealed class AzureBlobStorageCollection : ICollectionFixture<AzureBlobStorageBackend>;

[Collection(AzureBlobStorageBackend.Collection)]
public sealed class AzureBlobStorageLeaderElectionConformanceTests(AzureBlobStorageBackend backend) : LeaderElectionConformanceTests
{
    protected override IReadOnlyDictionary<string, KnownDeviation> KnownDeviations { get; } = new Dictionary<string, KnownDeviation>
    {
        ["LE-02"] = new("GetCurrentLeaderAsync creates an empty \"{}\" blob for an unknown group and returns a LeaderInfo with an empty LeaderId instead of null (issue #223)."),
        ["LE-05"] = new("A second TryAcquireLeadershipAsync by the leader tries to acquire the blob lease again, gets 409 and returns false (issue #224)."),
        ["LE-09"] = new("GetCurrentLeaderAsync and IsLeaderAsync read the blob without checking that its lease is active, so they report the leader after it released (or its lease expired) (issue #222)."),
        ["LE-11"] = new("Same cause as LE-09: the released leader is still reported (issue #222)."),
        ["LE-19"] = new("Canceled calls throw OperationCanceledException, but the last check of the rule fails for the reason of LE-02: GetCurrentLeaderAsync for the unknown group returns a LeaderInfo with an empty LeaderId instead of null (issue #223)."),
    };

    // A blob lease lasts between 15 and 60 seconds; the lock timeout of the call is not used.
    private static readonly TimeSpan leaseDuration = TimeSpan.FromSeconds(15);

    protected override LeaseTiming Timing { get; } = new(leaseDuration, leaseDuration);

    protected override ILeaderElectionProvider CreateProvider() =>
        new AzureBlobStorageLeaderElectionProvider(
            Options.Create(new AzureBlobStorageLeaderElectionOptions
            {
                ConnectionString = backend.ConnectionString,
                LeaseDuration = leaseDuration
            }),
            TestLogging.For<AzureBlobStorageLeaderElectionProvider>());
}

[Collection(AzureBlobStorageBackend.Collection)]
public sealed class AzureBlobStorageSemaphoreConformanceTests(AzureBlobStorageBackend backend) : FencingTokenSemaphoreConformanceTests
{
    protected override LeaseTiming Timing { get; } = LeaseTiming.FromCallerTimeout(TimeSpan.FromSeconds(2));

    protected override IFencingTokenSemaphoreProvider CreateProvider() =>
        new AzureBlobStorageSemaphoreProvider(
            Options.Create(new AzureBlobStorageSemaphoreOptions { ConnectionString = backend.ConnectionString }),
            TestLogging.For<AzureBlobStorageSemaphoreProvider>());
}
