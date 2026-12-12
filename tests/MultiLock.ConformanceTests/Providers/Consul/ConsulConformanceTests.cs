using Microsoft.Extensions.Options;
using MultiLock.ConformanceTests.Infrastructure;
using MultiLock.ConformanceTests.Rules;
using MultiLock.Consul;
using Testcontainers.Consul;
using Xunit;

namespace MultiLock.ConformanceTests.Providers.Consul;

/// <summary>
/// Starts one Consul agent for all Consul conformance tests.
/// </summary>
public sealed class ConsulBackend : IAsyncLifetime
{
    public const string Collection = "Consul conformance";

    /// <summary>
    /// The shortest session TTL that Consul accepts. Consul may keep a session for up to twice its
    /// TTL before it invalidates it, so a lease can stay held for up to <see cref="ExpiryWindow"/>.
    /// </summary>
    public static readonly TimeSpan SessionTtl = TimeSpan.FromSeconds(10);

    public static readonly TimeSpan ExpiryWindow = SessionTtl * 2;

    private readonly ConsulContainer container = new ConsulBuilder("hashicorp/consul:1.20").Build();

    public string Address => container.GetBaseAddress();

    public Task InitializeAsync() => container.StartAsync();

    public Task DisposeAsync() => container.DisposeAsync().AsTask();
}

[CollectionDefinition(ConsulBackend.Collection)]
public sealed class ConsulCollection : ICollectionFixture<ConsulBackend>;

[Collection(ConsulBackend.Collection)]
public sealed class ConsulLeaderElectionConformanceTests(ConsulBackend backend) : LeaderElectionConformanceTests
{
    protected override IReadOnlyDictionary<string, KnownDeviation> KnownDeviations { get; } = new Dictionary<string, KnownDeviation>
    {
        ["LE-05"] = new("A second TryAcquireLeadershipAsync by the leader creates a new session, which cannot lock the key that the first session holds, and returns false (issue #226)."),
        ["LE-09"] = new("GetCurrentLeaderAsync and IsLeaderAsync read the key without checking that a session still locks it, so they report the leader after it released (or its session expired) (issue #225)."),
        ["LE-11"] = new("Same cause as LE-09: the released leader is still reported (issue #225)."),
        ["LE-19"] = new("Catches the OperationCanceledException of a canceled call and throws LeaderElectionProviderException instead (issue #229)."),
    };

    protected override LeaseTiming Timing { get; } = new(ConsulBackend.SessionTtl, ConsulBackend.ExpiryWindow);

    protected override ILeaderElectionProvider CreateProvider() =>
        new ConsulLeaderElectionProvider(
            Options.Create(new ConsulLeaderElectionOptions
            {
                Address = backend.Address,
                SessionTtl = ConsulBackend.SessionTtl,
                // A lock delay holds a released key for a while; the rules expect a release to free it at once.
                SessionLockDelay = TimeSpan.Zero
            }),
            TestLogging.For<ConsulLeaderElectionProvider>());
}

[Collection(ConsulBackend.Collection)]
public sealed class ConsulSemaphoreConformanceTests(ConsulBackend backend) : FencingTokenSemaphoreConformanceTests
{
    protected override IReadOnlyDictionary<string, KnownDeviation> KnownDeviations { get; } = new Dictionary<string, KnownDeviation>
    {
        ["SEM-12"] = new("TryAcquireWithFencingTokenAsync writes the holder key first and rolls back when it then sees more than maxCount keys; when many contenders race for a free semaphore, every one of them can roll back and none gets a slot (issue #227).", Strict: false),
    };

    protected override LeaseTiming Timing { get; } = new(ConsulBackend.SessionTtl, ConsulBackend.ExpiryWindow);

    // The Consul provider does not report the tokens of holders (see SemaphoreHolder.FencingToken).
    protected override bool HoldersReportFencingTokens => false;

    protected override IFencingTokenSemaphoreProvider CreateProvider() =>
        new ConsulSemaphoreProvider(
            Options.Create(new ConsulSemaphoreOptions
            {
                Address = backend.Address,
                SessionTtl = ConsulBackend.SessionTtl,
                SessionLockDelay = TimeSpan.Zero
            }),
            TestLogging.For<ConsulSemaphoreProvider>());
}
