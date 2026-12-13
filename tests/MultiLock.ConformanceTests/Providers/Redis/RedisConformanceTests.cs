using Microsoft.Extensions.Options;
using MultiLock.ConformanceTests.Infrastructure;
using MultiLock.ConformanceTests.Rules;
using MultiLock.Redis;
using Testcontainers.Redis;
using Xunit;

namespace MultiLock.ConformanceTests.Providers.Redis;

/// <summary>
/// Starts one Redis container for all Redis conformance tests.
/// </summary>
public sealed class RedisBackend : IAsyncLifetime
{
    public const string Collection = "Redis conformance";

    private readonly RedisContainer container = new RedisBuilder("redis:7-alpine").Build();

    public string ConnectionString => container.GetConnectionString();

    public Task InitializeAsync() => container.StartAsync();

    public Task DisposeAsync() => container.DisposeAsync().AsTask();
}

[CollectionDefinition(RedisBackend.Collection)]
public sealed class RedisCollection : ICollectionFixture<RedisBackend>;

[Collection(RedisBackend.Collection)]
public sealed class RedisLeaderElectionConformanceTests(RedisBackend backend) : LeaderElectionConformanceTests
{
    protected override IReadOnlyDictionary<string, KnownDeviation> KnownDeviations { get; } = new Dictionary<string, KnownDeviation>
    {
        ["LE-05"] = new("TryAcquireLeadershipAsync uses SET NX, which fails when the key exists, also when the caller is the leader (issue #228)."),
        ["LE-19"] = new("The provider does not check the cancellation token (StackExchange.Redis takes none), so a canceled call runs (issue #230)."),
    };

    // Redis expires the leader key after LeaseDuration; the lock timeout of the call is not used.
    private static readonly TimeSpan leaseDuration = TimeSpan.FromSeconds(2);

    protected override LeaseTiming Timing { get; } = new(leaseDuration, leaseDuration);

    protected override ILeaderElectionProvider CreateProvider() =>
        new RedisLeaderElectionProvider(
            Options.Create(new RedisLeaderElectionOptions
            {
                ConnectionString = backend.ConnectionString,
                LeaseDuration = leaseDuration
            }),
            TestLogging.For<RedisLeaderElectionProvider>());
}

[Collection(RedisBackend.Collection)]
public sealed class RedisSemaphoreConformanceTests(RedisBackend backend) : FencingTokenSemaphoreConformanceTests
{
    protected override IReadOnlyDictionary<string, KnownDeviation> KnownDeviations { get; } = new Dictionary<string, KnownDeviation>
    {
        ["SEM-16"] = new("The provider does not check the cancellation token (StackExchange.Redis takes none), so a canceled call runs (issue #230)."),
    };

    protected override LeaseTiming Timing { get; } = LeaseTiming.FromCallerTimeout(TimeSpan.FromSeconds(2));

    protected override IFencingTokenSemaphoreProvider CreateProvider() =>
        new RedisSemaphoreProvider(
            Options.Create(new RedisSemaphoreOptions { ConnectionString = backend.ConnectionString }),
            TestLogging.For<RedisSemaphoreProvider>());
}
