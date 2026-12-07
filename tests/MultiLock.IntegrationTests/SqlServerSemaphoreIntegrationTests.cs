using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiLock.Exceptions;
using MultiLock.SqlServer;
using Shouldly;
using Xunit;

namespace MultiLock.IntegrationTests;

[Collection("SqlServer")]
public class SqlServerSemaphoreIntegrationTests : IAsyncLifetime
{
    private static readonly string ConnectionString =
        Environment.GetEnvironmentVariable("MULTILOCK_SQLSERVER_CONNECTION")
        ?? "Server=localhost,1433;Database=leaderelection;User Id=sa;Password=LeaderElection123!;TrustServerCertificate=True";
    private const string SchemaName = "dbo";
    private readonly ILoggerFactory loggerFactory;
    private readonly ILogger<SqlServerSemaphoreProvider> logger;

    // Unique per test-class-instance so parallel test runs and multiple [Fact] methods never share state.
    private readonly string tableName = $"test_semaphore_{Guid.NewGuid():N}";
    private readonly string semaphoreName = $"semaphore-{Guid.NewGuid():N}";

    public SqlServerSemaphoreIntegrationTests()
    {
        loggerFactory = LoggerFactory.Create(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Warning));
        logger = loggerFactory.CreateLogger<SqlServerSemaphoreProvider>();
    }

    public async Task InitializeAsync()
    {
        if (!await IsSqlServerAvailableAsync())
            throw new InvalidOperationException("SQL Server is not available. Make sure SQL Server is running on localhost:1433");
    }

    public async Task DisposeAsync()
    {
        // Drop the per-test table so the database stays clean across runs.
        try
        {
            await using var connection = new SqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = $"IF OBJECT_ID(N'[{SchemaName}].[{tableName}]', N'U') IS NOT NULL DROP TABLE [{SchemaName}].[{tableName}]";
            await cmd.ExecuteNonQueryAsync();
        }
        catch
        {
            // Best-effort cleanup — don't fail the test on teardown errors.
        }

        loggerFactory.Dispose();
    }

    [Fact]
    public async Task HealthCheck_WithSqlServer_ShouldReturnTrue()
    {
        // Arrange
        var options = CreateOptions();
        using var provider = new SqlServerSemaphoreProvider(Options.Create(options), logger);

        // Act
        bool isHealthy = await provider.HealthCheckAsync();

        // Assert
        isHealthy.ShouldBeTrue();
    }

    [Fact]
    public async Task TryAcquireAsync_WhenSemaphoreEmpty_ShouldSucceed()
    {
        // Arrange
        var options = CreateOptions();
        using var provider = new SqlServerSemaphoreProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string> { { "test", "value" } };

        // Act
        bool acquired = await provider.TryAcquireAsync(semaphoreName, "holder-1", 3, metadata, TimeSpan.FromMinutes(5));

        // Assert
        acquired.ShouldBeTrue();
    }

    [Fact]
    public async Task TryAcquireAsync_WhenSemaphoreFull_ShouldFail()
    {
        // Arrange
        var options = CreateOptions();
        using var provider = new SqlServerSemaphoreProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string>();
        const int maxCount = 2;

        (await provider.TryAcquireAsync(semaphoreName, "holder-1", maxCount, metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue("holder-1 should acquire a slot");
        (await provider.TryAcquireAsync(semaphoreName, "holder-2", maxCount, metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue("holder-2 should acquire a slot");

        // Act
        bool acquired = await provider.TryAcquireAsync(semaphoreName, "holder-3", maxCount, metadata, TimeSpan.FromMinutes(5));

        // Assert
        acquired.ShouldBeFalse();
    }

    [Fact]
    public async Task TryAcquireAsync_WhenHolderAlreadyHasSlot_ShouldRenew()
    {
        // Arrange
        var options = CreateOptions();
        using var provider = new SqlServerSemaphoreProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string> { { "key", "value" } };

        (await provider.TryAcquireAsync(semaphoreName, "holder-1", 3, metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue("holder-1 should acquire the initial slot");

        // Act
        bool acquired = await provider.TryAcquireAsync(semaphoreName, "holder-1", 3, metadata, TimeSpan.FromMinutes(5));

        // Assert
        acquired.ShouldBeTrue();
        int count = await provider.GetCurrentCountAsync(semaphoreName, TimeSpan.FromMinutes(5));
        count.ShouldBe(1);
    }

    [Fact]
    public async Task ReleaseAsync_ShouldAllowNewHolder()
    {
        // Arrange
        var options = CreateOptions();
        using var provider = new SqlServerSemaphoreProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string>();
        const int maxCount = 1;

        (await provider.TryAcquireAsync(semaphoreName, "holder-1", maxCount, metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue("holder-1 should acquire the initial slot");

        // Act
        await provider.ReleaseAsync(semaphoreName, "holder-1");
        bool acquired = await provider.TryAcquireAsync(semaphoreName, "holder-2", maxCount, metadata, TimeSpan.FromMinutes(5));

        // Assert
        acquired.ShouldBeTrue();
    }

    [Fact]
    public async Task UpdateHeartbeatAsync_WhenHolding_ShouldSucceed()
    {
        // Arrange
        var options = CreateOptions();
        using var provider = new SqlServerSemaphoreProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string> { { "key", "value" } };

        (await provider.TryAcquireAsync(semaphoreName, "holder-1", 3, metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue("holder-1 should acquire a slot");

        // Act
        bool updated = await provider.UpdateHeartbeatAsync(semaphoreName, "holder-1", metadata);

        // Assert
        updated.ShouldBeTrue();
    }

    [Fact]
    public async Task UpdateHeartbeatAsync_WhenNotHolding_ShouldFail()
    {
        // Arrange
        var options = CreateOptions();
        using var provider = new SqlServerSemaphoreProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string>();

        // Act
        bool updated = await provider.UpdateHeartbeatAsync(semaphoreName, "holder-1", metadata);

        // Assert
        updated.ShouldBeFalse();
    }

    [Fact]
    public async Task GetCurrentCountAsync_ShouldReturnCorrectCount()
    {
        // Arrange
        var options = CreateOptions();
        using var provider = new SqlServerSemaphoreProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string>();

        (await provider.TryAcquireAsync(semaphoreName, "holder-1", 5, metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue("holder-1 should acquire a slot");
        (await provider.TryAcquireAsync(semaphoreName, "holder-2", 5, metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue("holder-2 should acquire a slot");

        // Act
        int count = await provider.GetCurrentCountAsync(semaphoreName, TimeSpan.FromMinutes(5));

        // Assert
        count.ShouldBe(2);
    }

    [Fact]
    public async Task GetHoldersAsync_ShouldReturnAllHolders()
    {
        // Arrange
        var options = CreateOptions();
        using var provider = new SqlServerSemaphoreProvider(Options.Create(options), logger);
        var metadata1 = new Dictionary<string, string> { { "holder", "1" } };
        var metadata2 = new Dictionary<string, string> { { "holder", "2" } };

        (await provider.TryAcquireAsync(semaphoreName, "holder-1", 5, metadata1, TimeSpan.FromMinutes(5))).ShouldBeTrue("holder-1 should acquire a slot");
        (await provider.TryAcquireAsync(semaphoreName, "holder-2", 5, metadata2, TimeSpan.FromMinutes(5))).ShouldBeTrue("holder-2 should acquire a slot");

        // Act
        IReadOnlyList<SemaphoreHolder> holders = await provider.GetHoldersAsync(semaphoreName);

        // Assert
        holders.Count.ShouldBe(2);
        holders.ShouldContain(h => h.HolderId == "holder-1");
        holders.ShouldContain(h => h.HolderId == "holder-2");
    }

    [Fact]
    public async Task IsHoldingAsync_ShouldReturnCorrectStatus()
    {
        // Arrange
        var options = CreateOptions();
        using var provider = new SqlServerSemaphoreProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string>();

        // Act
        bool isHoldingBefore = await provider.IsHoldingAsync(semaphoreName, "holder-1");
        (await provider.TryAcquireAsync(semaphoreName, "holder-1", 3, metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue("holder-1 should acquire a slot");
        bool isHoldingAfter = await provider.IsHoldingAsync(semaphoreName, "holder-1");

        // Assert
        isHoldingBefore.ShouldBeFalse();
        isHoldingAfter.ShouldBeTrue();
    }

    [Fact]
    public async Task ConcurrentAcquire_ShouldRespectMaxCount()
    {
        // Arrange
        var options = CreateOptions();
        var metadata = new Dictionary<string, string>();
        const int maxCount = 3;
        const int holderCount = 10;

        // Create a single provider to ensure table is created before concurrent access
        using var mainProvider = new SqlServerSemaphoreProvider(Options.Create(options), logger);
        await mainProvider.HealthCheckAsync();

        var tasks = new List<Task<bool>>();

        // Act
        for (int i = 0; i < holderCount; i++)
        {
            int holderId = i;
            tasks.Add(Task.Run(async () =>
            {
                using var provider = new SqlServerSemaphoreProvider(Options.Create(options), logger);
                return await provider.TryAcquireAsync(
                    semaphoreName,
                    $"holder-{holderId}",
                    maxCount,
                    metadata,
                    TimeSpan.FromMinutes(5));
            }));
        }

        bool[] results = await Task.WhenAll(tasks);

        // Assert - exactly maxCount slots should have been acquired.
        // sp_getapplock with Exclusive mode under ReadCommitted serialises per-semaphore
        // acquisitions and prevents over-admission.
        // With holderCount >> maxCount all slots must be filled.
        int successCount = results.Count(r => r);
        successCount.ShouldBe(maxCount);

        // Verify that the provider's view of the count matches what the acquisitions returned.
        int reportedCount = await mainProvider.GetCurrentCountAsync(semaphoreName, TimeSpan.FromMinutes(5));
        reportedCount.ShouldBe(maxCount);
    }

    [Fact]
    public async Task TryAcquireAsync_AfterSlotTimeoutExpires_ShouldFreeSlot()
    {
        // Arrange
        var options = CreateOptions();
        using var provider = new SqlServerSemaphoreProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string>();
        TimeSpan slotTimeout = TimeSpan.FromSeconds(3);

        bool acquired1 = await provider.TryAcquireAsync(semaphoreName, "holder-1", 1, metadata, slotTimeout);
        bool acquiredBeforeExpiry = await provider.TryAcquireAsync(semaphoreName, "holder-2", 1, metadata, slotTimeout);
        int countBeforeExpiry = await provider.GetCurrentCountAsync(semaphoreName, slotTimeout);

        // Act - wait until holder-1's heartbeat is older than the slot timeout
        await Task.Delay(TimeSpan.FromSeconds(5));
        int countAfterExpiry = await provider.GetCurrentCountAsync(semaphoreName, slotTimeout);
        bool acquiredAfterExpiry = await provider.TryAcquireAsync(semaphoreName, "holder-2", 1, metadata, slotTimeout);

        // Assert
        acquired1.ShouldBeTrue();
        acquiredBeforeExpiry.ShouldBeFalse();
        countBeforeExpiry.ShouldBe(1);
        countAfterExpiry.ShouldBe(0);
        acquiredAfterExpiry.ShouldBeTrue();
        (await provider.IsHoldingAsync(semaphoreName, "holder-1")).ShouldBeFalse();
        (await provider.IsHoldingAsync(semaphoreName, "holder-2")).ShouldBeTrue();
    }

    [Fact]
    public async Task UpdateHeartbeatAsync_BeforeSlotTimeoutExpires_ShouldKeepSlot()
    {
        // Arrange
        var options = CreateOptions();
        using var provider = new SqlServerSemaphoreProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string>();
        TimeSpan slotTimeout = TimeSpan.FromSeconds(4);

        bool acquired1 = await provider.TryAcquireAsync(semaphoreName, "holder-1", 1, metadata, slotTimeout);

        // Act - keep the heartbeat fresh for longer than the slot timeout
        for (int i = 0; i < 3; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            (await provider.UpdateHeartbeatAsync(semaphoreName, "holder-1", metadata)).ShouldBeTrue();
        }

        int count = await provider.GetCurrentCountAsync(semaphoreName, slotTimeout);
        bool acquired2 = await provider.TryAcquireAsync(semaphoreName, "holder-2", 1, metadata, slotTimeout);

        // Assert
        acquired1.ShouldBeTrue();
        count.ShouldBe(1);
        acquired2.ShouldBeFalse();
        (await provider.IsHoldingAsync(semaphoreName, "holder-1")).ShouldBeTrue();
    }

    [Fact]
    public async Task ConcurrentInitialization_OfNewTable_ShouldNotFail()
    {
        // Several instances starting at once against a missing table must not fail while
        // creating the table and index. Each instance is a separate provider, so the in-process
        // initialization lock does not serialize them.
        const int iterations = 5;
        const int instanceCount = 8;
        const int maxCount = 3;

        for (int iteration = 0; iteration < iterations; iteration++)
        {
            string newTableName = $"test_semaphore_{Guid.NewGuid():N}";
            var options = CreateOptions();
            options.TableName = newTableName;

            var providers = Enumerable.Range(0, instanceCount)
                .Select(_ => new SqlServerSemaphoreProvider(Options.Create(options), logger))
                .ToList();

            try
            {
                // Act
                bool[] results = await Task.WhenAll(providers.Select((provider, i) => Task.Run(() =>
                    provider.TryAcquireAsync(
                        semaphoreName,
                        $"holder-{i}",
                        maxCount,
                        new Dictionary<string, string>(),
                        TimeSpan.FromMinutes(5)))));

                // Assert
                results.Count(r => r).ShouldBe(maxCount);
            }
            finally
            {
                foreach (SqlServerSemaphoreProvider provider in providers)
                    provider.Dispose();

                await DropTableAsync(newTableName);
            }
        }
    }

    private static async Task DropTableAsync(string tableToDrop)
    {
        try
        {
            await using var connection = new SqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using SqlCommand cmd = connection.CreateCommand();
            cmd.CommandText = $"IF OBJECT_ID(N'[{SchemaName}].[{tableToDrop}]', N'U') IS NOT NULL DROP TABLE [{SchemaName}].[{tableToDrop}]";
            await cmd.ExecuteNonQueryAsync();
        }
        catch
        {
            // Best-effort cleanup — don't fail the test on teardown errors.
        }
    }

    [Fact]
    public async Task TryAcquireWithFencingTokenAsync_ShouldIssueIncreasingTokens()
    {
        // Two provider instances stand for two processes that use the same table.
        var options = CreateOptions();
        using var provider1 = new SqlServerSemaphoreProvider(Options.Create(options), logger);
        using var provider2 = new SqlServerSemaphoreProvider(Options.Create(options), logger);

        await FencingTokenScenario.ShouldIssueIncreasingTokensAsync(provider1, provider2, semaphoreName);
    }

    [Fact]
    public async Task TryAcquireWithFencingTokenAsync_ConcurrentAcquirers_ShouldGetDistinctTokens()
    {
        var options = CreateOptions();
        using var provider = new SqlServerSemaphoreProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string>();
        const int holders = 10;

        SemaphoreAcquireResult[] results = await Task.WhenAll(Enumerable.Range(0, holders).Select(i => Task.Run(() =>
            provider.TryAcquireWithFencingTokenAsync(semaphoreName, $"holder-{i}", holders, metadata, TimeSpan.FromMinutes(5)))));

        results.ShouldAllBe(r => r.Acquired && r.FencingToken != null);
        results.Select(r => r.FencingToken!.Value).Distinct().Count().ShouldBe(holders);
    }

    [Fact]
    public async Task TryAcquireWithFencingTokenAsync_TableFromEarlierVersion_ShouldAddColumnAndIssueTokens()
    {
        // Arrange: the table of version 2.1.0 with one holder in it.
        await CreateTableOfEarlierVersionAsync();
        var options = CreateOptions();
        var metadata = new Dictionary<string, string>();
        using var provider1 = new SqlServerSemaphoreProvider(Options.Create(options), logger);
        using var provider2 = new SqlServerSemaphoreProvider(Options.Create(options), logger);

        // Act: the holder of the earlier version is renewed, and a new holder acquires.
        SemaphoreAcquireResult renewal = await provider1.TryAcquireWithFencingTokenAsync(
            semaphoreName, "old-holder", 2, metadata, TimeSpan.FromMinutes(5));
        SemaphoreAcquireResult newHolder = await provider2.TryAcquireWithFencingTokenAsync(
            semaphoreName, "new-holder", 2, metadata, TimeSpan.FromMinutes(5));

        // An INSERT of the earlier version (explicit column list, no token) must still work.
        await InsertHolderOfEarlierVersionAsync("other-semaphore", "old-insert");

        // Assert: the existing row got a token when the column was added, and a later
        // acquisition has a larger one.
        renewal.Acquired.ShouldBeTrue();
        long oldToken = renewal.FencingToken.ShouldNotBeNull();
        newHolder.FencingToken.ShouldNotBeNull().ShouldBeGreaterThan(oldToken);
        (await provider1.GetCurrentCountAsync(semaphoreName, TimeSpan.FromMinutes(5))).ShouldBe(2);
        (await provider1.IsHoldingAsync("other-semaphore", "old-insert")).ShouldBeTrue();

        await provider1.ReleaseAsync(semaphoreName, "old-holder");
        await provider2.ReleaseAsync(semaphoreName, "new-holder");
        await FencingTokenScenario.ShouldIssueIncreasingTokensAsync(provider1, provider2, semaphoreName);
    }

    [Fact]
    public async Task TryAcquireWithFencingTokenAsync_TableFromEarlierVersionWithoutAutoCreate_ShouldWorkWithoutToken()
    {
        // Arrange: the table of version 2.1.0, and a provider that must not change the schema.
        await CreateTableOfEarlierVersionAsync();
        var options = CreateOptions();
        options.AutoCreateTable = false;
        var metadata = new Dictionary<string, string>();
        using var provider = new SqlServerSemaphoreProvider(Options.Create(options), logger);

        // Act
        SemaphoreAcquireResult renewal = await provider.TryAcquireWithFencingTokenAsync(
            semaphoreName, "old-holder", 2, metadata, TimeSpan.FromMinutes(5));
        SemaphoreAcquireResult newHolder = await provider.TryAcquireWithFencingTokenAsync(
            semaphoreName, "new-holder", 2, metadata, TimeSpan.FromMinutes(5));
        SemaphoreAcquireResult full = await provider.TryAcquireWithFencingTokenAsync(
            semaphoreName, "third-holder", 2, metadata, TimeSpan.FromMinutes(5));
        IReadOnlyList<SemaphoreHolder> holders = await provider.GetHoldersAsync(semaphoreName);

        // Assert: the provider works as before and gives no token.
        renewal.ShouldBe(SemaphoreAcquireResult.Success(null));
        newHolder.ShouldBe(SemaphoreAcquireResult.Success(null));
        full.ShouldBe(SemaphoreAcquireResult.NotAcquired);
        holders.Count.ShouldBe(2);
        holders.ShouldAllBe(h => h.FencingToken == null);
        (await provider.UpdateHeartbeatAsync(semaphoreName, "new-holder", metadata)).ShouldBeTrue();
    }

    [Fact]
    public async Task TryAcquireWithFencingTokenAsync_WhenLoginMayNotAlterTheTable_ShouldWorkWithoutToken()
    {
        // Arrange: the table and the index of version 2.1.0, and a login that can read and write
        // the rows but is not permitted to change the table.
        await CreateTableOfEarlierVersionAsync();
        await ExecuteAsync($@"
            CREATE INDEX IX_{tableName}_SemaphoreName_LastHeartbeat
                ON [{SchemaName}].[{tableName}] (SemaphoreName, LastHeartbeat);");

        string loginName = $"ml_limited_{Guid.NewGuid():N}";
        string loginPassword = $"Ml!{Guid.NewGuid():N}";
        await ExecuteAsync($@"
            CREATE LOGIN [{loginName}] WITH PASSWORD = N'{loginPassword}', CHECK_POLICY = OFF;
            CREATE USER [{loginName}] FOR LOGIN [{loginName}];
            GRANT SELECT, INSERT, UPDATE, DELETE ON [{SchemaName}].[{tableName}] TO [{loginName}];");

        try
        {
            var options = CreateOptions();
            options.ConnectionString = new SqlConnectionStringBuilder(ConnectionString)
            {
                UserID = loginName,
                Password = loginPassword,
                // No pooled connection must stay open, or the login cannot be dropped.
                Pooling = false
            }.ConnectionString;
            var metadata = new Dictionary<string, string>();
            using var provider = new SqlServerSemaphoreProvider(Options.Create(options), logger);

            // Act: AutoCreateTable is on, so the provider tries to add the column and is refused.
            SemaphoreAcquireResult renewal = await provider.TryAcquireWithFencingTokenAsync(
                semaphoreName, "old-holder", 2, metadata, TimeSpan.FromMinutes(5));
            SemaphoreAcquireResult newHolder = await provider.TryAcquireWithFencingTokenAsync(
                semaphoreName, "new-holder", 2, metadata, TimeSpan.FromMinutes(5));
            SemaphoreAcquireResult full = await provider.TryAcquireWithFencingTokenAsync(
                semaphoreName, "third-holder", 2, metadata, TimeSpan.FromMinutes(5));
            IReadOnlyList<SemaphoreHolder> holders = await provider.GetHoldersAsync(semaphoreName);

            // Assert: the store continues to work, and the provider gives no token.
            renewal.ShouldBe(SemaphoreAcquireResult.Success(null));
            newHolder.ShouldBe(SemaphoreAcquireResult.Success(null));
            full.ShouldBe(SemaphoreAcquireResult.NotAcquired);
            holders.Count.ShouldBe(2);
            holders.ShouldAllBe(h => h.FencingToken == null);
            (await provider.UpdateHeartbeatAsync(semaphoreName, "new-holder", metadata)).ShouldBeTrue();
        }
        finally
        {
            await ExecuteAsync($@"
                DROP USER IF EXISTS [{loginName}];
                DROP LOGIN [{loginName}];");
        }
    }

    [Fact]
    public async Task TryAcquireWithFencingTokenAsync_WhenColumnCheckFails_ShouldThrowAndNotGuess()
    {
        // Arrange: the database does not exist, so the check for the column cannot run. With
        // AutoCreateTable = false this check is the first statement of the provider.
        var options = CreateOptions();
        options.AutoCreateTable = false;
        options.ConnectionString = new SqlConnectionStringBuilder(ConnectionString)
        {
            InitialCatalog = $"missing_{Guid.NewGuid():N}",
            ConnectRetryCount = 0,
            Pooling = false
        }.ConnectionString;
        using var provider = new SqlServerSemaphoreProvider(Options.Create(options), logger);

        // Act & Assert: the provider does not continue without knowing whether tokens are available.
        SemaphoreProviderException exception = await Should.ThrowAsync<SemaphoreProviderException>(
            () => provider.TryAcquireWithFencingTokenAsync(
                semaphoreName, "holder-1", 1, new Dictionary<string, string>(), TimeSpan.FromMinutes(5)));
        exception.Message.ShouldContain("fencing token column");
    }

    private static async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    // The DDL that version 2.1.0 ran, and one holder as that version inserted it.
    private async Task CreateTableOfEarlierVersionAsync()
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $@"
            CREATE TABLE [{SchemaName}].[{tableName}] (
                SemaphoreName NVARCHAR(255) NOT NULL,
                HolderId NVARCHAR(255) NOT NULL,
                AcquiredAt DATETIMEOFFSET NOT NULL,
                LastHeartbeat DATETIMEOFFSET NOT NULL,
                Metadata NVARCHAR(MAX) NULL,
                CONSTRAINT PK_{tableName} PRIMARY KEY (SemaphoreName, HolderId)
            );";
        await command.ExecuteNonQueryAsync();

        await InsertHolderOfEarlierVersionAsync(semaphoreName, "old-holder");
    }

    private async Task InsertHolderOfEarlierVersionAsync(string semaphore, string holderId)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $@"
            INSERT INTO [{SchemaName}].[{tableName}]
            (SemaphoreName, HolderId, AcquiredAt, LastHeartbeat, Metadata)
            VALUES (@SemaphoreName, @HolderId, SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET(), N'{{}}')";
        command.Parameters.AddWithValue("@SemaphoreName", semaphore);
        command.Parameters.AddWithValue("@HolderId", holderId);
        await command.ExecuteNonQueryAsync();
    }

    private SqlServerSemaphoreOptions CreateOptions() => new()
    {
        ConnectionString = ConnectionString,
        TableName = tableName,
        SchemaName = SchemaName,
        AutoCreateTable = true,
        CommandTimeoutSeconds = 30
    };

    private async Task<bool> IsSqlServerAvailableAsync()
    {
        try
        {
            var options = CreateOptions();
            using var provider = new SqlServerSemaphoreProvider(Options.Create(options), logger);
            return await provider.HealthCheckAsync();
        }
        catch
        {
            return false;
        }
    }
}

