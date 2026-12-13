using MultiLock.ConformanceTests.Infrastructure;
using MultiLock.ConformanceTests.Rules;
using MultiLock.InMemory;

namespace MultiLock.ConformanceTests.Providers.InMemory;

// The In-Memory provider keeps its state in the provider instance, so "another process" is a
// handle to the same instance, and a crashed process is a handle that stops sending heartbeats.

public sealed class InMemoryLeaderElectionConformanceTests : LeaderElectionConformanceTests
{
    protected override IReadOnlyDictionary<string, KnownDeviation> KnownDeviations { get; } = new Dictionary<string, KnownDeviation>
    {
        ["LE-19"] = new("The provider completes synchronously and does not check the cancellation token (issue #230)."),
    };

    private readonly InMemoryLeaderElectionProvider shared = new(TestLogging.For<InMemoryLeaderElectionProvider>());

    protected override LeaseTiming Timing { get; } = LeaseTiming.FromCallerTimeout(TimeSpan.FromSeconds(2));

    protected override ILeaderElectionProvider CreateProvider() => new SharedLeaderElectionProvider(shared);

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        shared.Dispose();
    }
}

public sealed class InMemorySemaphoreConformanceTests : FencingTokenSemaphoreConformanceTests
{
    protected override IReadOnlyDictionary<string, KnownDeviation> KnownDeviations { get; } = new Dictionary<string, KnownDeviation>
    {
        ["SEM-16"] = new("The provider completes synchronously and does not check the cancellation token (issue #230)."),
    };

    private readonly InMemorySemaphoreProvider shared = new(TestLogging.For<InMemorySemaphoreProvider>());

    protected override LeaseTiming Timing { get; } = LeaseTiming.FromCallerTimeout(TimeSpan.FromSeconds(2));

    protected override IFencingTokenSemaphoreProvider CreateProvider() => new SharedSemaphoreProvider(shared);

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        shared.Dispose();
    }
}
