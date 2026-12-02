using System.Data;
using Microsoft.Data.SqlClient;

namespace MultiLock.SqlServer;

/// <summary>
/// Runs the DDL that creates a provider's table and indexes so that several instances can do it
/// at the same time.
/// </summary>
/// <remarks>
/// <c>IF OBJECT_ID(...) IS NULL CREATE TABLE ...</c> is not safe when two sessions run it at the
/// same time: both can see that the table is missing, and the second <c>CREATE</c> then fails with
/// error 2714 (object already exists) or 1913 (index already exists). To prevent this, the DDL runs
/// in one transaction that first takes an exclusive application lock (<c>sp_getapplock</c>) for the
/// table.
/// </remarks>
internal static class SqlServerTableInitializer
{
    /// <summary>
    /// The number of times the DDL runs before an error caused by concurrent creation is passed on.
    /// A retry is only necessary when another process creates the same objects without the
    /// application lock, for example an older version of this library.
    /// </summary>
    private const int maxAttempts = 3;

    // Error numbers that mean another session created the same object at the same time.
    private const int objectAlreadyExists = 2714;
    private const int indexAlreadyExists = 1913;

    private const string appLockSql = @"
        DECLARE @result INT;
        EXEC @result = sp_getapplock
            @Resource    = @Resource,
            @LockMode    = 'Exclusive',
            @LockOwner   = 'Transaction',
            @LockTimeout = @TimeoutMs;
        IF @result < 0
            THROW 50001, 'sp_getapplock failed to acquire the table creation lock', 1;";

    /// <summary>
    /// Runs <paramref name="ddl"/> in a transaction while holding the table creation lock for
    /// <paramref name="schemaName"/>.<paramref name="tableName"/>.
    /// </summary>
    /// <param name="connectionString">The connection string.</param>
    /// <param name="schemaName">The schema of the table.</param>
    /// <param name="tableName">The name of the table.</param>
    /// <param name="ddl">The DDL statements to run. They must be idempotent.</param>
    /// <param name="commandTimeoutSeconds">The command timeout in seconds.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static async Task CreateIfNotExistsAsync(
        string connectionString,
        string schemaName,
        string tableName,
        string ddl,
        int commandTimeoutSeconds,
        CancellationToken cancellationToken)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await ExecuteLockedAsync(connectionString, schemaName, tableName, ddl, commandTimeoutSeconds, cancellationToken);
                return;
            }
            catch (SqlException ex) when (attempt < maxAttempts && IsConcurrentCreationError(ex))
            {
                // Another process created one of the objects at the same time without taking the
                // application lock. The transaction was rolled back, so run the DDL again. This
                // time the objects exist and the existence checks skip them.
            }
        }
    }

    private static async Task ExecuteLockedAsync(
        string connectionString,
        string schemaName,
        string tableName,
        string ddl,
        int commandTimeoutSeconds,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        // DDL is transactional in SQL Server. If any statement fails, nothing is left half created.
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

        try
        {
            await using (var lockCommand = new SqlCommand(appLockSql, connection, transaction))
            {
                lockCommand.CommandTimeout = commandTimeoutSeconds;
                // The prefix keeps this resource apart from the semaphore provider's locks, which
                // use the bare semaphore name. Identifiers are compared case-insensitively under
                // the default collation, so use one key for every spelling.
                lockCommand.Parameters.Add("@Resource", SqlDbType.NVarChar, 255).Value =
                    $"MultiLock.SqlServer:ddl:{schemaName}.{tableName}".ToLowerInvariant();
                lockCommand.Parameters.Add("@TimeoutMs", SqlDbType.Int).Value = commandTimeoutSeconds * 1000;
                await lockCommand.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var ddlCommand = new SqlCommand(ddl, connection, transaction))
            {
                ddlCommand.CommandTimeout = commandTimeoutSeconds;
                await ddlCommand.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            try { await transaction.RollbackAsync(CancellationToken.None); } catch { /* already rolled back */ }
            throw;
        }
    }

    private static bool IsConcurrentCreationError(SqlException ex)
    {
        foreach (SqlError error in ex.Errors)
        {
            if (error.Number is objectAlreadyExists or indexAlreadyExists)
                return true;
        }

        return false;
    }
}
