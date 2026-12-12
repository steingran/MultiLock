using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.Options;
using MultiLock.ConformanceTests.Infrastructure;
using MultiLock.ConformanceTests.Rules;
using MultiLock.ZooKeeper;
using Xunit;

namespace MultiLock.ConformanceTests.Providers.ZooKeeper;

/// <summary>
/// Starts one ZooKeeper server for all ZooKeeper conformance tests. Testcontainers has no
/// ZooKeeper module, so this uses a generic container.
/// </summary>
public sealed class ZooKeeperBackend : IAsyncLifetime
{
    public const string Collection = "ZooKeeper conformance";

    private const ushort clientPort = 2181;

    /// <summary>
    /// The session timeout of the providers. A crashed holder loses its ephemeral nodes when the
    /// server expires its session, so this is the expiry window.
    /// </summary>
    public static readonly TimeSpan SessionTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The reason of a known deviation that both ZooKeeper providers share.
    /// </summary>
    public const string NoConnectionLossRetry =
        "The provider throws on KeeperException.ConnectionLossException, which ZooKeeper documents as recoverable, " +
        "instead of retrying the operation; the long-running rule fails now and then.";

    private readonly IContainer container = new ContainerBuilder("zookeeper:3.9")
        .WithPortBinding(clientPort, assignRandomHostPort: true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("binding to port"))
        .Build();

    public string ConnectionString => $"{container.Hostname}:{container.GetMappedPublicPort(clientPort)}";

    public Task InitializeAsync() => container.StartAsync();

    public Task DisposeAsync() => container.DisposeAsync().AsTask();
}

[CollectionDefinition(ZooKeeperBackend.Collection)]
public sealed class ZooKeeperCollection : ICollectionFixture<ZooKeeperBackend>;

[Collection(ZooKeeperBackend.Collection)]
public sealed class ZooKeeperLeaderElectionConformanceTests(ZooKeeperBackend backend) : LeaderElectionConformanceTests
{
    protected override IReadOnlyDictionary<string, KnownDeviation> KnownDeviations { get; } = new Dictionary<string, KnownDeviation>
    {
        ["LE-06"] = new("A second TryAcquireLeadershipAsync by the leader reuses its election node, so LeadershipAcquiredAt keeps the time the node was created (issue #220)."),
        ["LE-15"] = new("TryAcquireLeadershipAsync sorts the election nodes by their full name (participant ID, then sequence) instead of by sequence number, so a participant whose ID sorts first becomes leader while another participant leads (issue #219).", Strict: false),
        ["LE-16"] = new("Same cause as LE-15: two participants can be leader at the same time (issue #219).", Strict: false),
        ["LE-18"] = new(ZooKeeperBackend.NoConnectionLossRetry + " (issue #231)", Strict: false),
    };

    protected override LeaseTiming Timing { get; } = new(ZooKeeperBackend.SessionTimeout, ZooKeeperBackend.SessionTimeout);

    protected override ILeaderElectionProvider CreateProvider() =>
        new ZooKeeperLeaderElectionProvider(
            Options.Create(new ZooKeeperLeaderElectionOptions
            {
                ConnectionString = backend.ConnectionString,
                SessionTimeout = ZooKeeperBackend.SessionTimeout
            }),
            TestLogging.For<ZooKeeperLeaderElectionProvider>());
}

[Collection(ZooKeeperBackend.Collection)]
public sealed class ZooKeeperSemaphoreConformanceTests(ZooKeeperBackend backend) : FencingTokenSemaphoreConformanceTests
{
    protected override IReadOnlyDictionary<string, KnownDeviation> KnownDeviations { get; } = new Dictionary<string, KnownDeviation>
    {
        ["SEM-03"] = new("IsHoldingAsync looks only at the nodes that this provider instance created, so another process never sees a holder (issue #221)."),
        ["SEM-06"] = new("Same cause as SEM-03: IsHoldingAsync in another process reports false for a holder (issue #221)."),
        ["SEM-15"] = new(ZooKeeperBackend.NoConnectionLossRetry + " (issue #231)", Strict: false),
    };

    protected override LeaseTiming Timing { get; } = new(ZooKeeperBackend.SessionTimeout, ZooKeeperBackend.SessionTimeout);

    protected override IFencingTokenSemaphoreProvider CreateProvider() =>
        new ZooKeeperSemaphoreProvider(
            Options.Create(new ZooKeeperSemaphoreOptions
            {
                ConnectionString = backend.ConnectionString,
                SessionTimeout = ZooKeeperBackend.SessionTimeout
            }),
            TestLogging.For<ZooKeeperSemaphoreProvider>());
}
