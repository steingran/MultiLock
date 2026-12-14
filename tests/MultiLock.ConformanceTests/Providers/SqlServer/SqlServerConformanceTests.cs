using Microsoft.Extensions.Options;
using MultiLock.ConformanceTests.Infrastructure;
using MultiLock.ConformanceTests.Rules;
using MultiLock.SqlServer;
using Testcontainers.MsSql;
using Xunit;

namespace MultiLock.ConformanceTests.Providers.SqlServer;

/// <summary>
/// Starts one SQL Server container for all SQL Server conformance tests.
/// </summary>
public sealed class SqlServerBackend : IAsyncLifetime
{
    public const string Collection = "SQL Server conformance";

    private readonly MsSqlContainer container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();

    public string ConnectionString => container.GetConnectionString();

    public Task InitializeAsync() => container.StartWithTimeoutAsync();

    public Task DisposeAsync() => container.DisposeAsync().AsTask();
}

[CollectionDefinition(SqlServerBackend.Collection)]
public sealed class SqlServerCollection : ICollectionFixture<SqlServerBackend>;

[Collection(SqlServerBackend.Collection)]
public sealed class SqlServerLeaderElectionConformanceTests(SqlServerBackend backend) : LeaderElectionConformanceTests
{
    protected override LeaseTiming Timing { get; } = LeaseTiming.FromCallerTimeout(TimeSpan.FromSeconds(2));

    protected override ILeaderElectionProvider CreateProvider() =>
        new SqlServerLeaderElectionProvider(
            Options.Create(new SqlServerLeaderElectionOptions { ConnectionString = backend.ConnectionString }),
            TestLogging.For<SqlServerLeaderElectionProvider>());
}

[Collection(SqlServerBackend.Collection)]
public sealed class SqlServerSemaphoreConformanceTests(SqlServerBackend backend) : FencingTokenSemaphoreConformanceTests
{
    protected override LeaseTiming Timing { get; } = LeaseTiming.FromCallerTimeout(TimeSpan.FromSeconds(2));

    protected override IFencingTokenSemaphoreProvider CreateProvider() =>
        new SqlServerSemaphoreProvider(
            Options.Create(new SqlServerSemaphoreOptions { ConnectionString = backend.ConnectionString }),
            TestLogging.For<SqlServerSemaphoreProvider>());
}
