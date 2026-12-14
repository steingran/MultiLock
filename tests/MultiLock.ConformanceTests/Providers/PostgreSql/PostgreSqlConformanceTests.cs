using Microsoft.Extensions.Options;
using MultiLock.ConformanceTests.Infrastructure;
using MultiLock.ConformanceTests.Rules;
using MultiLock.PostgreSQL;
using Testcontainers.PostgreSql;
using Xunit;

namespace MultiLock.ConformanceTests.Providers.PostgreSql;

/// <summary>
/// Starts one PostgreSQL container for all PostgreSQL conformance tests.
/// </summary>
public sealed class PostgreSqlBackend : IAsyncLifetime
{
    public const string Collection = "PostgreSQL conformance";

    private readonly PostgreSqlContainer container = new PostgreSqlBuilder("postgres:16-alpine").Build();

    public string ConnectionString => container.GetConnectionString();

    public Task InitializeAsync() => container.StartWithTimeoutAsync();

    public Task DisposeAsync() => container.DisposeAsync().AsTask();
}

[CollectionDefinition(PostgreSqlBackend.Collection)]
public sealed class PostgreSqlCollection : ICollectionFixture<PostgreSqlBackend>;

[Collection(PostgreSqlBackend.Collection)]
public sealed class PostgreSqlLeaderElectionConformanceTests(PostgreSqlBackend backend) : LeaderElectionConformanceTests
{
    protected override LeaseTiming Timing { get; } = LeaseTiming.FromCallerTimeout(TimeSpan.FromSeconds(2));

    protected override ILeaderElectionProvider CreateProvider() =>
        new PostgreSqlLeaderElectionProvider(
            Options.Create(new PostgreSqlLeaderElectionOptions { ConnectionString = backend.ConnectionString }),
            TestLogging.For<PostgreSqlLeaderElectionProvider>());
}

[Collection(PostgreSqlBackend.Collection)]
public sealed class PostgreSqlSemaphoreConformanceTests(PostgreSqlBackend backend) : FencingTokenSemaphoreConformanceTests
{
    protected override LeaseTiming Timing { get; } = LeaseTiming.FromCallerTimeout(TimeSpan.FromSeconds(2));

    protected override IFencingTokenSemaphoreProvider CreateProvider() =>
        new PostgreSqlSemaphoreProvider(
            Options.Create(new PostgreSqlSemaphoreOptions { ConnectionString = backend.ConnectionString }),
            TestLogging.For<PostgreSqlSemaphoreProvider>());
}
