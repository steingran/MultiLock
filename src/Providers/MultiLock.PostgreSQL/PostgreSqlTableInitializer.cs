using Npgsql;

namespace MultiLock.PostgreSQL;

/// <summary>
/// Runs the DDL that creates a provider's schema, table and indexes so that several
/// instances can do it at the same time.
/// </summary>
/// <remarks>
/// In PostgreSQL, <c>CREATE ... IF NOT EXISTS</c> is not safe when two sessions run it at the
/// same time: one of them can fail with a unique violation on a system catalog (for example
/// <c>pg_namespace_nspname_index</c> or <c>pg_type_typname_nsp_index</c>). To prevent this, the DDL
/// runs in one transaction that first takes a transaction-level advisory lock for the schema.
/// The lock is per schema, not per table, because <c>CREATE SCHEMA</c> also races between
/// providers that use different tables in the same schema.
/// </remarks>
internal static class PostgreSqlTableInitializer
{
    /// <summary>
    /// The number of times the DDL runs before an error caused by concurrent creation is
    /// passed on. A retry is only necessary when another process creates the same objects
    /// without the advisory lock, for example an older version of this library.
    /// </summary>
    private const int maxAttempts = 3;

    // The lock key is the first 64 bits of md5(key), the same scheme the semaphore provider
    // uses for its per-semaphore locks. md5() is stable across PostgreSQL versions.
    private const string advisoryLockSql =
        "SELECT pg_advisory_xact_lock(('x' || substr(md5(@LockKey), 1, 16))::bit(64)::bigint)";

    /// <summary>
    /// Runs <paramref name="ddl"/> in a transaction while holding the DDL advisory lock for
    /// <paramref name="schemaName"/>.
    /// </summary>
    /// <param name="connectionString">The connection string.</param>
    /// <param name="schemaName">The schema the DDL creates objects in.</param>
    /// <param name="ddl">The DDL statements to run. They must be idempotent.</param>
    /// <param name="commandTimeoutSeconds">The command timeout in seconds.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static async Task CreateIfNotExistsAsync(
        string connectionString,
        string schemaName,
        string ddl,
        int commandTimeoutSeconds,
        CancellationToken cancellationToken)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await ExecuteLockedAsync(connectionString, schemaName, ddl, commandTimeoutSeconds, cancellationToken);
                return;
            }
            catch (PostgresException ex) when (attempt < maxAttempts && IsConcurrentCreationError(ex))
            {
                // Another process created one of the objects at the same time without taking the
                // advisory lock. The transaction was rolled back, so run the DDL again. This time
                // the objects exist and the IF NOT EXISTS clauses skip them.
            }
        }
    }

    private static async Task ExecuteLockedAsync(
        string connectionString,
        string schemaName,
        string ddl,
        int commandTimeoutSeconds,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        // DDL is transactional in PostgreSQL. If any statement fails, nothing is left half created.
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (var lockCommand = new NpgsqlCommand(advisoryLockSql, connection, transaction))
        {
            lockCommand.CommandTimeout = commandTimeoutSeconds;
            // Unquoted identifiers are case-insensitive in PostgreSQL, so use one key for every spelling.
            lockCommand.Parameters.AddWithValue("@LockKey", $"MultiLock.PostgreSQL:ddl:{schemaName.ToLowerInvariant()}");
            await lockCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var ddlCommand = new NpgsqlCommand(ddl, connection, transaction))
        {
            ddlCommand.CommandTimeout = commandTimeoutSeconds;
            await ddlCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static bool IsConcurrentCreationError(PostgresException ex) =>
        ex.SqlState is PostgresErrorCodes.UniqueViolation      // 23505: duplicate key in a system catalog
            or PostgresErrorCodes.DuplicateTable               // 42P07: relation already exists
            or PostgresErrorCodes.DuplicateObject              // 42710: object (for example a type) already exists
            or PostgresErrorCodes.DuplicateSchema;             // 42P06: schema already exists
}
