using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiLock.SqlServer;
using MultiLock.Tests;
using Shouldly;
using Xunit;

namespace MultiLock.IntegrationTests;

[Collection("SqlServer")]
public class SqlServerIntegrationTests : IAsyncLifetime
{
    private static readonly string connectionString =
        Environment.GetEnvironmentVariable("MULTILOCK_SQLSERVER_CONNECTION")
        ?? "Server=tcp:localhost,1433;Database=leaderelection;User Id=sa;Password=LeaderElection123!;TrustServerCertificate=True;Encrypt=False;";
    private IHost? host1;
    private IHost? host2;
    private readonly ILogger<SqlServerLeaderElectionProvider> logger;

    public SqlServerIntegrationTests()
    {
        ILoggerFactory loggerFactory = LoggerFactory.Create(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Warning));
        logger = loggerFactory.CreateLogger<SqlServerLeaderElectionProvider>();
    }

    public async Task InitializeAsync()
    {
        // Wait for SQL Server to be ready
        await TestHelpers.WaitForConditionAsync(
            IsSqlServerAvailableAsync,
            TimeSpan.FromSeconds(30),
            CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        if (host1 != null)
        {
            await host1.StopAsync();
            host1.Dispose();
        }

        if (host2 != null)
        {
            await host2.StopAsync();
            host2.Dispose();
        }
    }

    [Fact]
    public async Task HealthCheck_WithSqlServer_ShouldReturnTrue()
    {
        // Arrange
        if (!await IsSqlServerAvailableAsync())
            Assert.Fail("SQL Server is not available");

        var options = new SqlServerLeaderElectionOptions
        {
            ConnectionString = connectionString,
            TableName = $"test_leader_election_{Guid.NewGuid():N}",
            SchemaName = "dbo",
            AutoCreateTable = true,
            CommandTimeoutSeconds = 30
        };

        using var provider = new SqlServerLeaderElectionProvider(Options.Create(options), logger);

        // Act
        bool isHealthy = await provider.HealthCheckAsync();

        // Assert
        isHealthy.ShouldBeTrue();
    }

    [Fact]
    public async Task TryAcquireLeadership_WithSqlServer_ShouldSucceed()
    {
        // Arrange
        if (!await IsSqlServerAvailableAsync())
            Assert.Fail("SQL Server is not available");

        string tableName = $"test_leader_election_{Guid.NewGuid():N}";
        var options = new SqlServerLeaderElectionOptions
        {
            ConnectionString = connectionString,
            TableName = tableName,
            SchemaName = "dbo",
            AutoCreateTable = true,
            CommandTimeoutSeconds = 30
        };

        using var provider = new SqlServerLeaderElectionProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string> { { "test", "value" } };

        // Act
        bool acquired = await provider.TryAcquireLeadershipAsync(
            "test-group",
            "participant-1",
            metadata,
            TimeSpan.FromMinutes(5));

        // Assert
        acquired.ShouldBeTrue();

        // Cleanup
        await provider.ReleaseLeadershipAsync("test-group", "participant-1");
    }

    [Fact]
    public async Task TryAcquireLeadership_WhenAlreadyAcquired_ShouldReturnFalse()
    {
        // Arrange
        if (!await IsSqlServerAvailableAsync())
            Assert.Fail("SQL Server is not available");

        string tableName = $"test_leader_election_{Guid.NewGuid():N}";
        var options = new SqlServerLeaderElectionOptions
        {
            ConnectionString = connectionString,
            TableName = tableName,
            SchemaName = "dbo",
            AutoCreateTable = true,
            CommandTimeoutSeconds = 30
        };

        using var provider1 = new SqlServerLeaderElectionProvider(Options.Create(options), logger);
        using var provider2 = new SqlServerLeaderElectionProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string> { { "test", "value" } };

        // Act
        bool acquired1 = await provider1.TryAcquireLeadershipAsync(
            "test-group",
            "participant-1",
            metadata,
            TimeSpan.FromMinutes(5));

        bool acquired2 = await provider2.TryAcquireLeadershipAsync(
            "test-group",
            "participant-2",
            metadata,
            TimeSpan.FromMinutes(5));

        // Assert
        acquired1.ShouldBeTrue();
        acquired2.ShouldBeFalse();

        // Cleanup
        await provider1.ReleaseLeadershipAsync("test-group", "participant-1");
    }

    [Fact]
    public async Task ReleaseLeadership_ShouldAllowNewLeader()
    {
        // Arrange
        if (!await IsSqlServerAvailableAsync())
            Assert.Fail("SQL Server is not available");

        string tableName = $"test_leader_election_{Guid.NewGuid():N}";
        var options = new SqlServerLeaderElectionOptions
        {
            ConnectionString = connectionString,
            TableName = tableName,
            SchemaName = "dbo",
            AutoCreateTable = true,
            CommandTimeoutSeconds = 30
        };

        using var provider1 = new SqlServerLeaderElectionProvider(Options.Create(options), logger);
        using var provider2 = new SqlServerLeaderElectionProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string> { { "test", "value" } };

        // Act
        bool acquired1 = await provider1.TryAcquireLeadershipAsync(
            "test-group",
            "participant-1",
            metadata,
            TimeSpan.FromMinutes(5));

        acquired1.ShouldBeTrue();

        await provider1.ReleaseLeadershipAsync("test-group", "participant-1");

        bool acquired2 = await provider2.TryAcquireLeadershipAsync(
            "test-group",
            "participant-2",
            metadata,
            TimeSpan.FromMinutes(5));

        // Assert
        acquired2.ShouldBeTrue();

        // Cleanup
        await provider2.ReleaseLeadershipAsync("test-group", "participant-2");
    }

    [Fact]
    public async Task TryAcquireLeadership_AfterLockTimeoutExpires_ShouldAllowTakeover()
    {
        // Arrange
        string tableName = $"test_leader_election_{Guid.NewGuid():N}";
        SqlServerLeaderElectionOptions options = CreateOptions(tableName);

        try
        {
            using var provider1 = new SqlServerLeaderElectionProvider(Options.Create(options), logger);
            using var provider2 = new SqlServerLeaderElectionProvider(Options.Create(options), logger);
            var metadata = new Dictionary<string, string>();
            TimeSpan lockTimeout = TimeSpan.FromSeconds(3);

            bool acquired1 = await provider1.TryAcquireLeadershipAsync("test-group", "participant-1", metadata, lockTimeout);
            bool acquiredBeforeExpiry = await provider2.TryAcquireLeadershipAsync("test-group", "participant-2", metadata, lockTimeout);

            // Act - wait until participant-1's heartbeat is older than the lock timeout
            await Task.Delay(TimeSpan.FromSeconds(5));
            bool acquiredAfterExpiry = await provider2.TryAcquireLeadershipAsync("test-group", "participant-2", metadata, lockTimeout);

            // Assert
            acquired1.ShouldBeTrue();
            acquiredBeforeExpiry.ShouldBeFalse();
            acquiredAfterExpiry.ShouldBeTrue();
            (await provider2.IsLeaderAsync("test-group", "participant-2")).ShouldBeTrue();
            (await provider1.UpdateHeartbeatAsync("test-group", "participant-1", metadata)).ShouldBeFalse();
        }
        finally
        {
            await DropTableAsync(tableName);
        }
    }

    [Fact]
    public async Task UpdateHeartbeat_BeforeLockTimeoutExpires_ShouldPreventTakeover()
    {
        // Arrange
        string tableName = $"test_leader_election_{Guid.NewGuid():N}";
        SqlServerLeaderElectionOptions options = CreateOptions(tableName);

        try
        {
            using var provider1 = new SqlServerLeaderElectionProvider(Options.Create(options), logger);
            using var provider2 = new SqlServerLeaderElectionProvider(Options.Create(options), logger);
            var metadata = new Dictionary<string, string>();
            TimeSpan lockTimeout = TimeSpan.FromSeconds(4);

            bool acquired1 = await provider1.TryAcquireLeadershipAsync("test-group", "participant-1", metadata, lockTimeout);

            // Act - keep the heartbeat fresh for longer than the lock timeout
            for (int i = 0; i < 3; i++)
            {
                await Task.Delay(TimeSpan.FromSeconds(2));
                (await provider1.UpdateHeartbeatAsync("test-group", "participant-1", metadata)).ShouldBeTrue();
            }

            bool acquired2 = await provider2.TryAcquireLeadershipAsync("test-group", "participant-2", metadata, lockTimeout);

            // Assert
            acquired1.ShouldBeTrue();
            acquired2.ShouldBeFalse();
            (await provider1.IsLeaderAsync("test-group", "participant-1")).ShouldBeTrue();
        }
        finally
        {
            await DropTableAsync(tableName);
        }
    }

    [Fact]
    public async Task Initialization_WhenAnotherSessionCreatesTableWithoutLock_ShouldSucceed()
    {
        // Simulates a process that creates the table without the application lock, for example
        // an older version of this library during a rolling upgrade. The other session creates
        // the table in an open transaction. The provider waits for that transaction, then finds
        // the table and adds the missing index. SqlServerTableInitializerIntegrationTests covers
        // the retry that runs when the CREATE itself fails.
        string tableName = $"test_leader_election_{Guid.NewGuid():N}";
        SqlServerLeaderElectionOptions options = CreateOptions(tableName);

        try
        {
            await using var otherConnection = new SqlConnection(connectionString);
            await otherConnection.OpenAsync();
            await using var otherTransaction = (SqlTransaction)await otherConnection.BeginTransactionAsync();
            await using (SqlCommand create = otherConnection.CreateCommand())
            {
                create.Transaction = otherTransaction;
                create.CommandText = $@"
                    CREATE TABLE [dbo].[{tableName}] (
                        ElectionGroup NVARCHAR(255) NOT NULL PRIMARY KEY,
                        LeaderId NVARCHAR(255) NOT NULL,
                        LeadershipAcquiredAt DATETIMEOFFSET NOT NULL,
                        LastHeartbeat DATETIMEOFFSET NOT NULL,
                        Metadata NVARCHAR(MAX) NULL
                    );";
                await create.ExecuteNonQueryAsync();
            }

            using var provider = new SqlServerLeaderElectionProvider(Options.Create(options), logger);

            // Act
            Task<bool> acquireTask = provider.TryAcquireLeadershipAsync(
                "test-group", "participant-1", new Dictionary<string, string>(), TimeSpan.FromMinutes(5));

            // Give the provider time to reach the table creation, which waits for the other transaction.
            await Task.Delay(TimeSpan.FromSeconds(2));
            acquireTask.IsCompleted.ShouldBeFalse();
            await otherTransaction.CommitAsync();

            bool acquired = await acquireTask.WaitAsync(TimeSpan.FromSeconds(30));

            // Assert
            acquired.ShouldBeTrue();
            (await IndexExistsAsync(tableName, $"IX_{tableName}_LastHeartbeat")).ShouldBeTrue();
        }
        finally
        {
            await DropTableAsync(tableName);
        }
    }

    [Fact]
    public async Task ConcurrentInitialization_OfNewTable_ShouldNotFail()
    {
        // Several instances starting at once against a missing table must not fail while
        // creating the table and index. Each instance is a separate provider, so the in-process
        // initialization lock does not serialize them. Each instance uses its own election group,
        // so this test checks only table creation.
        const int iterations = 5;
        const int instanceCount = 8;

        for (int iteration = 0; iteration < iterations; iteration++)
        {
            string tableName = $"test_leader_election_{Guid.NewGuid():N}";
            SqlServerLeaderElectionOptions options = CreateOptions(tableName);

            var providers = Enumerable.Range(0, instanceCount)
                .Select(_ => new SqlServerLeaderElectionProvider(Options.Create(options), logger))
                .ToList();

            try
            {
                // Act
                bool[] results = await Task.WhenAll(providers.Select((provider, i) => Task.Run(() =>
                    provider.TryAcquireLeadershipAsync(
                        $"test-group-{i}",
                        $"participant-{i}",
                        new Dictionary<string, string>(),
                        TimeSpan.FromMinutes(5)))));

                // Assert
                results.ShouldAllBe(r => r);
            }
            finally
            {
                foreach (SqlServerLeaderElectionProvider provider in providers)
                    provider.Dispose();

                await DropTableAsync(tableName);
            }
        }
    }

    [Fact]
    public async Task ConcurrentAcquisition_WhenBlockedRowIsRolledBack_ShouldElectExactlyOneLeader()
    {
        // Another session inserts a row for the group and does not commit, so every participant
        // waits on that row. When the row is rolled back, they all continue at once and find no
        // row. Only one of them may insert; the others must see its row and lose, not fail with
        // a primary key violation.
        const int participantCount = 6;

        string tableName = $"test_leader_election_{Guid.NewGuid():N}";
        SqlServerLeaderElectionOptions options = CreateOptions(tableName);
        const string electionGroup = "blocked-group";

        var providers = Enumerable.Range(0, participantCount)
            .Select(_ => new SqlServerLeaderElectionProvider(Options.Create(options), logger))
            .ToList();

        try
        {
            foreach (SqlServerLeaderElectionProvider provider in providers)
                (await provider.GetCurrentLeaderAsync("unused-group")).ShouldBeNull();

            await using var blocker = new SqlConnection(connectionString);
            await blocker.OpenAsync();
            await using SqlTransaction transaction = (SqlTransaction)await blocker.BeginTransactionAsync();
            int blockerSessionId;
            await using (SqlCommand command = blocker.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = $@"
                    INSERT INTO [dbo].[{tableName}] (ElectionGroup, LeaderId, LeadershipAcquiredAt, LastHeartbeat, Metadata)
                    VALUES (@ElectionGroup, 'blocker', SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET(), NULL);
                    SELECT @@SPID;";
                command.Parameters.AddWithValue("@ElectionGroup", electionGroup);
                blockerSessionId = Convert.ToInt32(await command.ExecuteScalarAsync());
            }

            // Act
            Task<bool>[] attempts = providers.Select((provider, i) => Task.Run(() =>
                provider.TryAcquireLeadershipAsync(
                    electionGroup,
                    $"participant-{i}",
                    new Dictionary<string, string>(),
                    TimeSpan.FromMinutes(5)))).ToArray();

            // Wait until every participant is waiting on a lock, then remove the row.
            await TestHelpers.WaitForConditionAsync(
                async () => await CountBlockedSessionsAsync(blockerSessionId) >= participantCount,
                TimeSpan.FromSeconds(30),
                CancellationToken.None);
            (await CountBlockedSessionsAsync(blockerSessionId)).ShouldBeGreaterThanOrEqualTo(participantCount);

            await transaction.RollbackAsync();
            bool[] results = await Task.WhenAll(attempts);

            // Assert
            results.Count(r => r).ShouldBe(1);
        }
        finally
        {
            foreach (SqlServerLeaderElectionProvider provider in providers)
                provider.Dispose();

            await DropTableAsync(tableName);
        }
    }

    [Fact]
    public async Task ConcurrentAcquisition_OfNewGroup_ShouldElectExactlyOneLeader()
    {
        // Several participants that race for a group with no row yet must not all insert one:
        // exactly one must win, and none must fail with a primary key violation.
        const int iterations = 30;
        const int participantCount = 12;

        string tableName = $"test_leader_election_{Guid.NewGuid():N}";
        SqlServerLeaderElectionOptions options = CreateOptions(tableName);

        var providers = Enumerable.Range(0, participantCount)
            .Select(_ => new SqlServerLeaderElectionProvider(Options.Create(options), logger))
            .ToList();

        try
        {
            // Create the table first, so that the race is only about the row.
            foreach (SqlServerLeaderElectionProvider provider in providers)
                (await provider.GetCurrentLeaderAsync("unused-group")).ShouldBeNull();

            for (int iteration = 0; iteration < iterations; iteration++)
            {
                string electionGroup = $"race-group-{iteration}";
                using var ready = new CountdownEvent(participantCount);
                using var start = new ManualResetEventSlim();

                Task<bool>[] attempts = providers.Select((provider, i) => Task.Factory.StartNew(() =>
                {
                    ready.Signal();
                    start.Wait();
                    return provider.TryAcquireLeadershipAsync(
                        electionGroup,
                        $"participant-{i}",
                        new Dictionary<string, string>(),
                        TimeSpan.FromMinutes(5));
                }, TaskCreationOptions.LongRunning).Unwrap()).ToArray();

                // Start all participants at once, after every one of them is waiting.
                ready.Wait();
                start.Set();
                bool[] results = await Task.WhenAll(attempts);

                // Assert
                results.Count(r => r).ShouldBe(1, $"iteration {iteration}");
            }
        }
        finally
        {
            foreach (SqlServerLeaderElectionProvider provider in providers)
                provider.Dispose();

            await DropTableAsync(tableName);
        }
    }

    [Fact]
    public async Task UpdateHeartbeat_AsLeader_ShouldSucceed()
    {
        // Arrange
        if (!await IsSqlServerAvailableAsync())
            Assert.Fail("SQL Server is not available");

        string tableName = $"test_leader_election_{Guid.NewGuid():N}";
        var options = new SqlServerLeaderElectionOptions
        {
            ConnectionString = connectionString,
            TableName = tableName,
            SchemaName = "dbo",
            AutoCreateTable = true,
            CommandTimeoutSeconds = 30
        };

        using var provider = new SqlServerLeaderElectionProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string> { { "test", "value" } };

        // Act
        bool acquired = await provider.TryAcquireLeadershipAsync(
            "test-group",
            "participant-1",
            metadata,
            TimeSpan.FromMinutes(5));

        bool heartbeatUpdated = await provider.UpdateHeartbeatAsync("test-group", "participant-1", metadata);

        // Assert
        acquired.ShouldBeTrue();
        heartbeatUpdated.ShouldBeTrue();

        // Cleanup
        await provider.ReleaseLeadershipAsync("test-group", "participant-1");
    }

    [Fact]
    public async Task UpdateHeartbeat_AsNonLeader_ShouldReturnFalse()
    {
        // Arrange
        if (!await IsSqlServerAvailableAsync())
            Assert.Fail("SQL Server is not available");

        string tableName = $"test_leader_election_{Guid.NewGuid():N}";
        var options = new SqlServerLeaderElectionOptions
        {
            ConnectionString = connectionString,
            TableName = tableName,
            SchemaName = "dbo",
            AutoCreateTable = true,
            CommandTimeoutSeconds = 30
        };

        using var provider = new SqlServerLeaderElectionProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string> { { "test", "value" } };

        // Act
        bool heartbeatUpdated = await provider.UpdateHeartbeatAsync("test-group", "participant-1", metadata);

        // Assert
        heartbeatUpdated.ShouldBeFalse();
    }

    [Fact]
    public async Task IsLeader_ShouldReturnCorrectStatus()
    {
        // Arrange
        if (!await IsSqlServerAvailableAsync())
            Assert.Fail("SQL Server is not available");

        string tableName = $"test_leader_election_{Guid.NewGuid():N}";
        var options = new SqlServerLeaderElectionOptions
        {
            ConnectionString = connectionString,
            TableName = tableName,
            SchemaName = "dbo",
            AutoCreateTable = true,
            CommandTimeoutSeconds = 30
        };

        using var provider = new SqlServerLeaderElectionProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string> { { "test", "value" } };

        // Act
        bool isLeaderBefore = await provider.IsLeaderAsync("test-group", "participant-1");

        bool acquired = await provider.TryAcquireLeadershipAsync(
            "test-group",
            "participant-1",
            metadata,
            TimeSpan.FromMinutes(5));

        bool isLeaderAfter = await provider.IsLeaderAsync("test-group", "participant-1");

        // Assert
        isLeaderBefore.ShouldBeFalse();
        acquired.ShouldBeTrue();
        isLeaderAfter.ShouldBeTrue();

        // Cleanup
        await provider.ReleaseLeadershipAsync("test-group", "participant-1");
    }



    [Fact]
    public async Task GetCurrentLeader_ShouldReturnLeaderInfo()
    {
        // Arrange
        if (!await IsSqlServerAvailableAsync())
            Assert.Fail("SQL Server is not available");

        string tableName = $"test_leader_election_{Guid.NewGuid():N}";
        var options = new SqlServerLeaderElectionOptions
        {
            ConnectionString = connectionString,
            TableName = tableName,
            SchemaName = "dbo",
            AutoCreateTable = true,
            CommandTimeoutSeconds = 30
        };

        using var provider = new SqlServerLeaderElectionProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string> { { "test", "value" } };

        // Act
        bool acquired = await provider.TryAcquireLeadershipAsync(
            "test-group",
            "participant-1",
            metadata,
            TimeSpan.FromMinutes(5));

        LeaderInfo? leaderInfo = await provider.GetCurrentLeaderAsync("test-group");

        // Assert
        acquired.ShouldBeTrue();
        leaderInfo.ShouldNotBeNull();
        leaderInfo.LeaderId.ShouldBe("participant-1");
        leaderInfo.Metadata.ContainsKey("test").ShouldBeTrue();
        leaderInfo.Metadata["test"].ShouldBe("value");

        // Cleanup
        await provider.ReleaseLeadershipAsync("test-group", "participant-1");
    }

    [Fact]
    public async Task SqlServer_LeaderElection_ShouldWork()
    {
        // Arrange
        if (!await IsSqlServerAvailableAsync())
            Assert.Fail("SQL Server is not available");

        host1 = CreateHost("participant-1");
        host2 = CreateHost("participant-2");

        await host1.StartAsync();
        await host2.StartAsync();

        ILeaderElectionService leaderElection1 = host1.Services.GetRequiredService<ILeaderElectionService>();
        ILeaderElectionService leaderElection2 = host2.Services.GetRequiredService<ILeaderElectionService>();

        // Start the services - this will trigger the initial election process
        await leaderElection1.StartAsync();
        await leaderElection2.StartAsync();

        // Wait a bit for the initial election process to complete
        await Task.Delay(TimeSpan.FromSeconds(1));

        // Act & Assert
        // After StartAsync, one should be leader and the other should not
        bool isLeader1 = leaderElection1.IsLeader;
        bool isLeader2 = leaderElection2.IsLeader;

        // One should become leader, the other should not
        (isLeader1 != isLeader2).ShouldBeTrue("Exactly one participant should become leader");

        ILeaderElectionService leader = isLeader1 ? leaderElection1 : leaderElection2;
        ILeaderElectionService follower = isLeader1 ? leaderElection2 : leaderElection1;

        // Verify leadership status
        leader.IsLeader.ShouldBeTrue();
        follower.IsLeader.ShouldBeFalse();

        // Get current leader info
        LeaderInfo? leaderInfo = await leader.GetCurrentLeaderAsync();
        leaderInfo.ShouldNotBeNull();
        leaderInfo.LeaderId.ShouldBe(isLeader1 ? "participant-1" : "participant-2");

        // Release leadership
        await leader.ReleaseLeadershipAsync();

        // Verify leadership is released
        leader.IsLeader.ShouldBeFalse();

        // The other participant should be able to become leader now
        bool becameLeader = await follower.TryAcquireLeadershipAsync();
        becameLeader.ShouldBeTrue();
        follower.IsLeader.ShouldBeTrue();
    }

    private static IHost CreateHost(string participantId)
    {
        return Host.CreateDefaultBuilder()
            .ConfigureServices(services =>
            {
                services.AddLogging(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Warning));
                services.AddSqlServerLeaderElection(connectionString, options =>
                {
                    options.ElectionGroup = "integration-test";
                    options.ParticipantId = participantId;
                    options.HeartbeatInterval = TimeSpan.FromSeconds(5);
                    options.HeartbeatTimeout = TimeSpan.FromSeconds(15);
                });
            })
            .Build();
    }

    private static SqlServerLeaderElectionOptions CreateOptions(string tableName) => new()
    {
        ConnectionString = connectionString,
        TableName = tableName,
        SchemaName = "dbo",
        AutoCreateTable = true,
        CommandTimeoutSeconds = 30
    };

    private static async Task<bool> IndexExistsAsync(string tableName, string indexName)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(1) FROM sys.indexes WHERE name = @IndexName AND object_id = OBJECT_ID(@TableName)";
        command.Parameters.AddWithValue("@IndexName", indexName);
        command.Parameters.AddWithValue("@TableName", $"[dbo].[{tableName}]");
        return Convert.ToInt32(await command.ExecuteScalarAsync()) > 0;
    }

    private static async Task<int> CountBlockedSessionsAsync(int blockerSessionId)
    {
        // Counts sessions in this database that wait on a lock, other than the blocker itself.
        // A participant may wait on the blocker or on another participant.
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = @"
            SELECT COUNT(1) FROM sys.dm_exec_requests
            WHERE database_id = DB_ID() AND blocking_session_id <> 0 AND session_id <> @BlockerSessionId";
        command.Parameters.AddWithValue("@BlockerSessionId", blockerSessionId);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task DropTableAsync(string tableName)
    {
        try
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();
            await using SqlCommand command = connection.CreateCommand();
            command.CommandText = $"IF OBJECT_ID(N'[dbo].[{tableName}]', N'U') IS NOT NULL DROP TABLE [dbo].[{tableName}]";
            await command.ExecuteNonQueryAsync();
        }
        catch
        {
            // Best-effort cleanup — don't fail the test on teardown errors.
        }
    }

    private async Task<bool> IsSqlServerAvailableAsync()
    {
        try
        {
            var options = new SqlServerLeaderElectionOptions
            {
                ConnectionString = connectionString,
                TableName = "health_check"
            };

            using var provider = new SqlServerLeaderElectionProvider(
                Options.Create(options),
                logger);

            return await provider.HealthCheckAsync();
        }
        catch
        {
            return false;
        }
    }
}
