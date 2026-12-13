using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiLock.Exceptions;
using MultiLock.PostgreSQL;
using Npgsql;
using Shouldly;
using Xunit;

namespace MultiLock.IntegrationTests;

[Collection("PostgreSQL")]
public class PostgreSqlSemaphoreIntegrationTests : IAsyncLifetime
{
    private static readonly string connectionString =
        Environment.GetEnvironmentVariable("MULTILOCK_POSTGRES_CONNECTION")
        ?? "Host=localhost;Database=leaderelection;Username=leaderelection;Password=leaderelection123";
    private const string schemaName = "public";
    private readonly ILogger<PostgreSqlSemaphoreProvider> logger;

    // Unique per test-class-instance so parallel test runs and multiple [Fact] methods never share state.
    private readonly string tableName = $"test_semaphore_{Guid.NewGuid():N}";
    private readonly string semaphoreName = $"semaphore-{Guid.NewGuid():N}";

    public PostgreSqlSemaphoreIntegrationTests()
    {
        ILoggerFactory loggerFactory = LoggerFactory.Create(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Warning));
        logger = loggerFactory.CreateLogger<PostgreSqlSemaphoreProvider>();
    }

    public async Task InitializeAsync()
    {
        // Verify PostgreSQL is available before running tests
        if (!await IsPostgreSqlAvailableAsync())
            throw new InvalidOperationException("PostgreSQL is not available. Make sure PostgreSQL is running on localhost:5432");
    }

    public async Task DisposeAsync()
    {
        // Drop the per-test table so the database stays clean across runs.
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = $"""DROP TABLE IF EXISTS "{schemaName}"."{tableName}" """;
            await cmd.ExecuteNonQueryAsync();
        }
        catch
        {
            // Best-effort cleanup — don't fail the test on teardown errors.
        }
    }

    [Fact]
    public async Task HealthCheck_WithPostgreSQL_ShouldReturnTrue()
    {
        // Arrange
        var options = CreateOptions();
        using var provider = new PostgreSqlSemaphoreProvider(Options.Create(options), logger);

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
        using var provider = new PostgreSqlSemaphoreProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string> { { "test", "value" } };

        // Act
        bool acquired = await provider.TryAcquireAsync(
            semaphoreName,
            "holder-1",
            3,
            metadata,
            TimeSpan.FromMinutes(5));

        // Assert
        acquired.ShouldBeTrue();
    }

    [Fact]
    public async Task TryAcquireAsync_WhenSemaphoreFull_ShouldFail()
    {
        // Arrange
        var options = CreateOptions();
        using var provider = new PostgreSqlSemaphoreProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string>();
        const int maxCount = 2;

        // Fill the semaphore
        (await provider.TryAcquireAsync(semaphoreName, "holder-1", maxCount, metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        (await provider.TryAcquireAsync(semaphoreName, "holder-2", maxCount, metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();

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
        using var provider = new PostgreSqlSemaphoreProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string> { { "key", "value" } };

        (await provider.TryAcquireAsync(semaphoreName, "holder-1", 3, metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();

        // Act - try to acquire again with same holder
        bool acquired = await provider.TryAcquireAsync(semaphoreName, "holder-1", 3, metadata, TimeSpan.FromMinutes(5));

        // Assert
        acquired.ShouldBeTrue();
        int count = await provider.GetCurrentCountAsync(semaphoreName, TimeSpan.FromMinutes(5));
        count.ShouldBe(1); // Should still be 1, not 2
    }

    [Fact]
    public async Task ReleaseAsync_ShouldAllowNewHolder()
    {
        // Arrange
        var options = CreateOptions();
        using var provider = new PostgreSqlSemaphoreProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string>();
        const int maxCount = 1;

        (await provider.TryAcquireAsync(semaphoreName, "holder-1", maxCount, metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();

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
        using var provider = new PostgreSqlSemaphoreProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string> { { "key", "value" } };

        (await provider.TryAcquireAsync(semaphoreName, "holder-1", 3, metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();

        var updatedMetadata = new Dictionary<string, string> { { "key", "updated-value" } };

        // Act
        bool updated = await provider.UpdateHeartbeatAsync(semaphoreName, "holder-1", updatedMetadata);

        // Assert
        updated.ShouldBeTrue();
    }

    [Fact]
    public async Task UpdateHeartbeatAsync_WhenNotHolding_ShouldFail()
    {
        // Arrange
        var options = CreateOptions();
        using var provider = new PostgreSqlSemaphoreProvider(Options.Create(options), logger);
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
        using var provider = new PostgreSqlSemaphoreProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string>();

        (await provider.TryAcquireAsync(semaphoreName, "holder-1", 5, metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        (await provider.TryAcquireAsync(semaphoreName, "holder-2", 5, metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();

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
        using var provider = new PostgreSqlSemaphoreProvider(Options.Create(options), logger);
        var metadata1 = new Dictionary<string, string> { { "holder", "1" } };
        var metadata2 = new Dictionary<string, string> { { "holder", "2" } };

        (await provider.TryAcquireAsync(semaphoreName, "holder-1", 5, metadata1, TimeSpan.FromMinutes(5))).ShouldBeTrue();
        (await provider.TryAcquireAsync(semaphoreName, "holder-2", 5, metadata2, TimeSpan.FromMinutes(5))).ShouldBeTrue();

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
        using var provider = new PostgreSqlSemaphoreProvider(Options.Create(options), logger);
        var metadata = new Dictionary<string, string>();

        // Act
        bool isHoldingBefore = await provider.IsHoldingAsync(semaphoreName, "holder-1");
        (await provider.TryAcquireAsync(semaphoreName, "holder-1", 3, metadata, TimeSpan.FromMinutes(5))).ShouldBeTrue();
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
        using var mainProvider = new PostgreSqlSemaphoreProvider(Options.Create(options), logger);

        // Initialize the table by doing a health check
        await mainProvider.HealthCheckAsync();

        var tasks = new List<Task<bool>>();

        // Act - try to acquire with many holders concurrently using separate providers
        for (int i = 0; i < holderCount; i++)
        {
            int holderId = i;
            tasks.Add(Task.Run(async () =>
            {
                using var provider = new PostgreSqlSemaphoreProvider(Options.Create(options), logger);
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
        // The provider uses pg_advisory_xact_lock under ReadCommitted, which serialises
        // per-semaphore acquisitions and prevents over-admission.
        // With holderCount >> maxCount all slots should be filled.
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
        using var provider = new PostgreSqlSemaphoreProvider(Options.Create(options), logger);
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
    public async Task ConcurrentInitialization_InNewSchema_ShouldNotFail()
    {
        // Several instances starting at once against an empty schema must not fail while
        // creating the schema, table and index (CREATE ... IF NOT EXISTS is not safe under
        // concurrency in PostgreSQL). Each instance is a separate provider, so the in-process
        // initialization lock does not serialize them.
        const int iterations = 5;
        const int instanceCount = 8;
        const int maxCount = 3;

        for (int iteration = 0; iteration < iterations; iteration++)
        {
            string newSchemaName = $"test_schema_{Guid.NewGuid():N}";
            var options = new PostgreSqlSemaphoreOptions
            {
                ConnectionString = connectionString,
                TableName = "semaphore",
                SchemaName = newSchemaName,
                AutoCreateTable = true,
                CommandTimeoutSeconds = 30
            };

            var providers = Enumerable.Range(0, instanceCount)
                .Select(_ => new PostgreSqlSemaphoreProvider(Options.Create(options), logger))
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
                foreach (PostgreSqlSemaphoreProvider provider in providers)
                    provider.Dispose();

                await DropSchemaAsync(newSchemaName);
            }
        }
    }

    private static async Task DropSchemaAsync(string schemaToDrop)
    {
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"""DROP SCHEMA IF EXISTS "{schemaToDrop}" CASCADE""";
            await command.ExecuteNonQueryAsync();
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
        using var provider1 = new PostgreSqlSemaphoreProvider(Options.Create(options), logger);
        using var provider2 = new PostgreSqlSemaphoreProvider(Options.Create(options), logger);

        await FencingTokenScenario.ShouldIssueIncreasingTokensAsync(provider1, provider2, semaphoreName);
    }

    [Fact]
    public async Task TryAcquireWithFencingTokenAsync_ConcurrentAcquirers_ShouldGetDistinctTokens()
    {
        var options = CreateOptions();
        using var provider = new PostgreSqlSemaphoreProvider(Options.Create(options), logger);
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
        using var provider1 = new PostgreSqlSemaphoreProvider(Options.Create(options), logger);
        using var provider2 = new PostgreSqlSemaphoreProvider(Options.Create(options), logger);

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
        using var provider = new PostgreSqlSemaphoreProvider(Options.Create(options), logger);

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
    public async Task TryAcquireWithFencingTokenAsync_WhenColumnCannotBeAdded_ShouldWorkWithoutToken()
    {
        // Arrange: the table of version 2.1.0 with a child table. PostgreSQL refuses to add an
        // identity column to a table that has child tables, so the ALTER TABLE of the provider
        // fails, as it does for a role that is not permitted to change the table.
        await CreateTableOfEarlierVersionAsync();
        string childTableName = $"{tableName}_child";
        await ExecuteAsync($"CREATE TABLE {schemaName}.{childTableName} () INHERITS ({schemaName}.{tableName});");

        try
        {
            var options = CreateOptions();
            var metadata = new Dictionary<string, string>();
            using var provider = new PostgreSqlSemaphoreProvider(Options.Create(options), logger);

            // Act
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
            await ExecuteAsync($"DROP TABLE IF EXISTS {schemaName}.{childTableName};");
        }
    }

    [Fact]
    public async Task TryAcquireWithFencingTokenAsync_WhenColumnCheckFails_ShouldThrowAndNotGuess()
    {
        // Arrange: the database does not exist, so the check for the column cannot run. With
        // AutoCreateTable = false this check is the first statement of the provider.
        var options = CreateOptions();
        options.AutoCreateTable = false;
        options.ConnectionString = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Database = $"missing_{Guid.NewGuid():N}",
            Pooling = false
        }.ConnectionString;
        using var provider = new PostgreSqlSemaphoreProvider(Options.Create(options), logger);

        // Act & Assert: the provider does not continue without knowing whether tokens are available.
        SemaphoreProviderException exception = await Should.ThrowAsync<SemaphoreProviderException>(
            () => provider.TryAcquireWithFencingTokenAsync(
                semaphoreName, "holder-1", 1, new Dictionary<string, string>(), TimeSpan.FromMinutes(5)));
        exception.Message.ShouldContain("fencing token column");
    }

    private static async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    // The DDL that version 2.1.0 ran, and one holder as that version inserted it.
    private async Task CreateTableOfEarlierVersionAsync()
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $@"
            CREATE TABLE {schemaName}.{tableName} (
                semaphore_name VARCHAR(255) NOT NULL,
                holder_id VARCHAR(255) NOT NULL,
                acquired_at TIMESTAMPTZ NOT NULL,
                last_heartbeat TIMESTAMPTZ NOT NULL,
                metadata JSONB NOT NULL DEFAULT '{{}}'::jsonb,
                PRIMARY KEY (semaphore_name, holder_id)
            );";
        await command.ExecuteNonQueryAsync();

        await InsertHolderOfEarlierVersionAsync(semaphoreName, "old-holder");
    }

    private async Task InsertHolderOfEarlierVersionAsync(string semaphore, string holderId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $@"
            INSERT INTO {schemaName}.{tableName}
                (semaphore_name, holder_id, acquired_at, last_heartbeat, metadata)
            VALUES (@SemaphoreName, @HolderId, now(), now(), '{{}}'::jsonb)";
        command.Parameters.AddWithValue("@SemaphoreName", semaphore);
        command.Parameters.AddWithValue("@HolderId", holderId);
        await command.ExecuteNonQueryAsync();
    }

    private PostgreSqlSemaphoreOptions CreateOptions() => new()
    {
        ConnectionString = connectionString,
        TableName = tableName,
        SchemaName = schemaName,
        AutoCreateTable = true,
        CommandTimeoutSeconds = 30
    };

    private async Task<bool> IsPostgreSqlAvailableAsync()
    {
        try
        {
            var options = new PostgreSqlSemaphoreOptions
            {
                ConnectionString = connectionString,
                TableName = "health_check"
            };

            using var provider = new PostgreSqlSemaphoreProvider(Options.Create(options), logger);
            return await provider.HealthCheckAsync();
        }
        catch
        {
            return false;
        }
    }
}

