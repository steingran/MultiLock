using Microsoft.Data.SqlClient;
using MultiLock.SqlServer;
using Shouldly;
using Xunit;

namespace MultiLock.IntegrationTests;

/// <summary>
/// Tests the retry in <see cref="SqlServerTableInitializer"/>. A real concurrent creation that
/// fails with error 2714 or 1913 is hard to cause on purpose, so these tests pass DDL that fails
/// with error 2714 on chosen attempts. A sequence counts the attempts: a value taken from a
/// sequence is not rolled back with the transaction.
/// </summary>
[Collection("SqlServer")]
public class SqlServerTableInitializerIntegrationTests : IAsyncLifetime
{
    private static readonly string connectionString =
        Environment.GetEnvironmentVariable("MULTILOCK_SQLSERVER_CONNECTION")
        ?? "Server=tcp:localhost,1433;Database=leaderelection;User Id=sa;Password=LeaderElection123!;TrustServerCertificate=True;Encrypt=False;";

    private readonly string existingTableName = $"test_initializer_existing_{Guid.NewGuid():N}";
    private readonly string sequenceName = $"test_initializer_attempts_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await ExecuteAsync($@"
            CREATE TABLE [dbo].[{existingTableName}] (Id INT NOT NULL);
            CREATE SEQUENCE [dbo].[{sequenceName}] AS INT START WITH 1 INCREMENT BY 1;");
    }

    public async Task DisposeAsync()
    {
        try
        {
            await ExecuteAsync($@"
                IF OBJECT_ID(N'[dbo].[{existingTableName}]', N'U') IS NOT NULL DROP TABLE [dbo].[{existingTableName}];
                IF OBJECT_ID(N'[dbo].[{sequenceName}]', N'SO') IS NOT NULL DROP SEQUENCE [dbo].[{sequenceName}];");
        }
        catch
        {
            // Best-effort cleanup — don't fail the test on teardown errors.
        }
    }

    [Fact]
    public async Task CreateIfNotExistsAsync_WhenFirstAttemptHitsConcurrentCreation_ShouldRetryAndSucceed()
    {
        // Arrange - the first attempt creates a table that already exists (error 2714)
        string ddl = FailOnAttempts(maxFailingAttempt: 1);

        // Act
        await SqlServerTableInitializer.CreateIfNotExistsAsync(
            connectionString, "dbo", existingTableName, ddl, 30, CancellationToken.None);

        // Assert
        (await GetAttemptCountAsync()).ShouldBe(2);
    }

    [Fact]
    public async Task CreateIfNotExistsAsync_WhenEveryAttemptHitsConcurrentCreation_ShouldThrowAfterThreeAttempts()
    {
        // Arrange
        string ddl = FailOnAttempts(maxFailingAttempt: int.MaxValue);

        // Act
        SqlException ex = await Should.ThrowAsync<SqlException>(() => SqlServerTableInitializer.CreateIfNotExistsAsync(
            connectionString, "dbo", existingTableName, ddl, 30, CancellationToken.None));

        // Assert
        ex.Number.ShouldBe(2714);
        (await GetAttemptCountAsync()).ShouldBe(3);
    }

    [Fact]
    public async Task CreateIfNotExistsAsync_WhenDdlFailsForAnotherReason_ShouldNotRetry()
    {
        // Arrange - count the attempt, then fail with an error that is not about concurrent creation
        string ddl = $@"
            DECLARE @attempt INT = NEXT VALUE FOR [dbo].[{sequenceName}];
            THROW 50000, 'not a concurrent creation error', 1;";

        // Act
        SqlException ex = await Should.ThrowAsync<SqlException>(() => SqlServerTableInitializer.CreateIfNotExistsAsync(
            connectionString, "dbo", existingTableName, ddl, 30, CancellationToken.None));

        // Assert
        ex.Number.ShouldBe(50000);
        (await GetAttemptCountAsync()).ShouldBe(1);
    }

    private string FailOnAttempts(int maxFailingAttempt) => $@"
        DECLARE @attempt INT = NEXT VALUE FOR [dbo].[{sequenceName}];
        IF @attempt <= {maxFailingAttempt}
            CREATE TABLE [dbo].[{existingTableName}] (Id INT NOT NULL);";

    private async Task<int> GetAttemptCountAsync()
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = "SELECT CAST(current_value AS INT) FROM sys.sequences WHERE object_id = OBJECT_ID(@SequenceName)";
        command.Parameters.AddWithValue("@SequenceName", $"[dbo].[{sequenceName}]");
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}
