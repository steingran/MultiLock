using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiLock.Exceptions;

namespace MultiLock.SqlServer;

/// <summary>
/// SQL Server implementation of the semaphore provider.
/// </summary>
/// <remarks>
/// <para>
/// Fencing tokens come from the identity column <c>FencingToken</c> of the holders table. SQL
/// Server gives each inserted row a larger value and does not use a value again after a row is
/// deleted. Acquisitions of one semaphore name are serialized by an application lock, so a later
/// acquisition always gets a larger token. The values are shared by all semaphore names in the
/// table, so the tokens of one semaphore have gaps.
/// </para>
/// <para>
/// With <see cref="SqlServerSemaphoreOptions.AutoCreateTable"/> the provider adds the column to a
/// table that an earlier version created. If the column is missing (the option is off, or the
/// account is not permitted to change the table), the provider works as before and the token is
/// <see langword="null"/>. To add the column manually, run
/// <c>ALTER TABLE [schema].[table] ADD FencingToken BIGINT IDENTITY(1,1) NOT NULL</c>.
/// Do not use <c>TRUNCATE TABLE</c> or <c>DBCC CHECKIDENT</c> on the table: they set the counter back.
/// </para>
/// <para>
/// Lease times come from the database clock (<c>SYSUTCDATETIME()</c>), not from the clock of this process, so that
/// participants on machines whose clocks differ agree on when a lease expires. For this reason the
/// provider takes no <see cref="TimeProvider"/>.
/// </para>
/// </remarks>
public sealed class SqlServerSemaphoreProvider : IFencingTokenSemaphoreProvider
{
    internal const string FencingTokenColumn = "FencingToken";

    private readonly SqlServerSemaphoreOptions options;
    private readonly ILogger<SqlServerSemaphoreProvider> logger;
    private readonly SemaphoreSlim initializationLock = new(1, 1);
    private volatile bool isInitialized;
    private volatile bool isDisposed;

    // True when the holders table has the FencingToken identity column. Set during initialization.
    private volatile bool hasFencingTokenColumn;

    /// <summary>
    /// Initializes a new instance of the <see cref="SqlServerSemaphoreProvider"/> class.
    /// </summary>
    /// <param name="options">The SQL Server options.</param>
    /// <param name="logger">The logger.</param>
    public SqlServerSemaphoreProvider(
        IOptions<SqlServerSemaphoreOptions> options,
        ILogger<SqlServerSemaphoreProvider> logger)
    {
        this.options = options.Value;
        this.logger = logger;

        this.options.Validate();
    }

    /// <inheritdoc />
    public async Task<bool> TryAcquireAsync(
        string semaphoreName,
        string holderId,
        int maxCount,
        IReadOnlyDictionary<string, string> metadata,
        TimeSpan slotTimeout,
        CancellationToken cancellationToken = default)
    {
        SemaphoreAcquireResult result = await TryAcquireWithFencingTokenAsync(
            semaphoreName, holderId, maxCount, metadata, slotTimeout, cancellationToken);
        return result.Acquired;
    }

    /// <inheritdoc />
    public async Task<SemaphoreAcquireResult> TryAcquireWithFencingTokenAsync(
        string semaphoreName,
        string holderId,
        int maxCount,
        IReadOnlyDictionary<string, string> metadata,
        TimeSpan slotTimeout,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateSemaphoreName(semaphoreName);
        ParameterValidation.ValidateHolderId(holderId);
        ParameterValidation.ValidateMaxCount(maxCount);
        ParameterValidation.ValidateMetadata(metadata);
        ParameterValidation.ValidateSlotTimeout(slotTimeout);
        await EnsureInitializedAsync(cancellationToken);

        try
        {
            await using var connection = new SqlConnection(options.ConnectionString);
            await connection.OpenAsync(cancellationToken);

            string metadataJson = JsonSerializer.Serialize(metadata);

            // ReadCommitted is sufficient because sp_getapplock below provides an exclusive
            // per-semaphore serialisation point. SERIALIZABLE + range locks on an empty table
            // causes deadlocks: two concurrent transactions take key-range locks on the empty
            // SemaphoreName range, then deadlock when both try to INSERT.
            await using var transaction = connection.BeginTransaction(System.Data.IsolationLevel.ReadCommitted);

            try
            {
                // Acquire an exclusive application lock for this semaphore name, scoped to the
                // transaction lifetime. sp_getapplock serialises all concurrent callers without
                // requiring any existing rows (unlike UPDLOCK/HOLDLOCK on an empty range).
                // Return values: 0 = granted, 1 = granted after waiting; < 0 = error/timeout.
                // After the lock is granted, read the database clock once. The cleanup, renew and
                // insert below all use this value, so that holders whose clocks differ agree on
                // when a slot has expired, and a caller that waited for the lock does not write a
                // timestamp from before the wait.
                const string appLockSql = @"
                    DECLARE @result INT;
                    EXEC @result = sp_getapplock
                        @Resource    = @SemaphoreName,
                        @LockMode    = 'Exclusive',
                        @LockOwner   = 'Transaction',
                        @LockTimeout = @TimeoutMs;
                    IF @result < 0
                        THROW 50001, 'sp_getapplock failed to acquire exclusive lock', 1;
                    SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), 0);";

                DateTimeOffset now;
                await using (var lockCommand = new SqlCommand(appLockSql, connection, transaction))
                {
                    lockCommand.CommandTimeout = options.CommandTimeoutSeconds;
                    lockCommand.Parameters.AddWithValue("@SemaphoreName", semaphoreName);
                    lockCommand.Parameters.AddWithValue("@TimeoutMs", options.CommandTimeoutSeconds * 1000);
                    now = (DateTimeOffset)(await lockCommand.ExecuteScalarAsync(cancellationToken))!;
                }

                // Clean up expired holders
                string cleanupSql = $@"
                    DELETE FROM [{options.SchemaName}].[{options.TableName}]
                    WHERE SemaphoreName = @SemaphoreName
                      AND LastHeartbeat < DATEADD(millisecond, -@SlotTimeoutMs, @Now)";

                await using (var cleanupCommand = new SqlCommand(cleanupSql, connection, transaction))
                {
                    cleanupCommand.CommandTimeout = options.CommandTimeoutSeconds;
                    cleanupCommand.Parameters.AddWithValue("@SemaphoreName", semaphoreName);
                    cleanupCommand.Parameters.Add("@SlotTimeoutMs", SqlDbType.Int).Value = ToMilliseconds(slotTimeout);
                    cleanupCommand.Parameters.Add("@Now", SqlDbType.DateTimeOffset).Value = now;
                    await cleanupCommand.ExecuteNonQueryAsync(cancellationToken);
                }

                // Check if holder already exists (renewal case). The query returns one row with the
                // token of the slot (NULL when the table has no token column), or no row.
                string tokenExpression = hasFencingTokenColumn ? FencingTokenColumn : "CAST(NULL AS BIGINT)";
                string checkExistingSql = $@"
                    SELECT {tokenExpression} FROM [{options.SchemaName}].[{options.TableName}]
                    WHERE SemaphoreName = @SemaphoreName AND HolderId = @HolderId";

                await using (var checkCommand = new SqlCommand(checkExistingSql, connection, transaction))
                {
                    checkCommand.CommandTimeout = options.CommandTimeoutSeconds;
                    checkCommand.Parameters.AddWithValue("@SemaphoreName", semaphoreName);
                    checkCommand.Parameters.AddWithValue("@HolderId", holderId);

                    bool exists;
                    long? existingToken = null;
                    await using (SqlDataReader existingReader = await checkCommand.ExecuteReaderAsync(cancellationToken))
                    {
                        exists = await existingReader.ReadAsync(cancellationToken);
                        if (exists && !await existingReader.IsDBNullAsync(0, cancellationToken))
                            existingToken = existingReader.GetInt64(0);
                    }

                    if (exists)
                    {
                        string renewSql = $@"
                            UPDATE [{options.SchemaName}].[{options.TableName}]
                            SET LastHeartbeat = @Now, Metadata = @Metadata
                            WHERE SemaphoreName = @SemaphoreName AND HolderId = @HolderId";

                        await using var renewCommand = new SqlCommand(renewSql, connection, transaction);
                        renewCommand.CommandTimeout = options.CommandTimeoutSeconds;
                        renewCommand.Parameters.AddWithValue("@SemaphoreName", semaphoreName);
                        renewCommand.Parameters.AddWithValue("@HolderId", holderId);
                        renewCommand.Parameters.Add("@Now", SqlDbType.DateTimeOffset).Value = now;
                        renewCommand.Parameters.AddWithValue("@Metadata", metadataJson);
                        await renewCommand.ExecuteNonQueryAsync(cancellationToken);

                        await transaction.CommitAsync(cancellationToken);
                        logger.LogInformation("Renewed slot for holder {HolderId} in semaphore {SemaphoreName}",
                            holderId, semaphoreName);
                        // A renewal keeps the token of the slot.
                        return SemaphoreAcquireResult.Success(existingToken);
                    }
                }

                // Count current holders (app lock guarantees no concurrent mutations)
                string countSql = $@"
                    SELECT COUNT(1) FROM [{options.SchemaName}].[{options.TableName}]
                    WHERE SemaphoreName = @SemaphoreName";

                int currentCount;
                await using (var countCommand = new SqlCommand(countSql, connection, transaction))
                {
                    countCommand.CommandTimeout = options.CommandTimeoutSeconds;
                    countCommand.Parameters.AddWithValue("@SemaphoreName", semaphoreName);
                    currentCount = Convert.ToInt32(await countCommand.ExecuteScalarAsync(cancellationToken));
                }

                if (currentCount >= maxCount)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    logger.LogDebug("Failed to acquire slot for holder {HolderId} in semaphore {SemaphoreName} - full ({CurrentCount}/{MaxCount})",
                        holderId, semaphoreName, currentCount, maxCount);
                    return SemaphoreAcquireResult.NotAcquired;
                }

                // Insert new holder. The identity column gives the new row its fencing token.
                // SCOPE_IDENTITY() is used (not an OUTPUT clause), because OUTPUT without INTO fails
                // on a table that has a trigger.
                string insertSql = $@"
                    INSERT INTO [{options.SchemaName}].[{options.TableName}]
                    (SemaphoreName, HolderId, AcquiredAt, LastHeartbeat, Metadata)
                    VALUES (@SemaphoreName, @HolderId, @Now, @Now, @Metadata);
                    SELECT {(hasFencingTokenColumn ? "CAST(SCOPE_IDENTITY() AS BIGINT)" : "CAST(NULL AS BIGINT)")};";

                long? fencingToken;
                await using (var insertCommand = new SqlCommand(insertSql, connection, transaction))
                {
                    insertCommand.CommandTimeout = options.CommandTimeoutSeconds;
                    insertCommand.Parameters.AddWithValue("@SemaphoreName", semaphoreName);
                    insertCommand.Parameters.AddWithValue("@HolderId", holderId);
                    insertCommand.Parameters.Add("@Now", SqlDbType.DateTimeOffset).Value = now;
                    insertCommand.Parameters.AddWithValue("@Metadata", metadataJson);
                    object? insertedToken = await insertCommand.ExecuteScalarAsync(cancellationToken);
                    fencingToken = insertedToken is null or DBNull ? null : Convert.ToInt64(insertedToken);
                }

                await transaction.CommitAsync(cancellationToken);
                logger.LogInformation("Acquired slot for holder {HolderId} in semaphore {SemaphoreName}",
                    holderId, semaphoreName);
                return SemaphoreAcquireResult.Success(fencingToken);
            }
            catch
            {
                try { await transaction.RollbackAsync(CancellationToken.None); } catch { /* already rolled back */ }
                throw;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error acquiring slot for holder {HolderId} in semaphore {SemaphoreName}",
                holderId, semaphoreName);
            throw new SemaphoreProviderException("Failed to acquire semaphore slot", ex);
        }
    }

    /// <inheritdoc />
    public async Task ReleaseAsync(
        string semaphoreName,
        string holderId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateSemaphoreName(semaphoreName);
        ParameterValidation.ValidateHolderId(holderId);
        await EnsureInitializedAsync(cancellationToken);

        try
        {
            await using var connection = new SqlConnection(options.ConnectionString);
            await connection.OpenAsync(cancellationToken);

            string sql = $@"
                DELETE FROM [{options.SchemaName}].[{options.TableName}]
                WHERE SemaphoreName = @SemaphoreName AND HolderId = @HolderId";

            await using var command = new SqlCommand(sql, connection);
            command.CommandTimeout = options.CommandTimeoutSeconds;
            command.Parameters.AddWithValue("@SemaphoreName", semaphoreName);
            command.Parameters.AddWithValue("@HolderId", holderId);

            int rowsAffected = await command.ExecuteNonQueryAsync(cancellationToken);

            logger.LogInformation("Released slot for holder {HolderId} in semaphore {SemaphoreName}. Rows affected: {RowsAffected}",
                holderId, semaphoreName, rowsAffected);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error releasing slot for holder {HolderId} in semaphore {SemaphoreName}",
                holderId, semaphoreName);
            throw new SemaphoreProviderException("Failed to release semaphore slot", ex);
        }
    }

    /// <inheritdoc />
    public async Task<bool> UpdateHeartbeatAsync(
        string semaphoreName,
        string holderId,
        IReadOnlyDictionary<string, string> metadata,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateSemaphoreName(semaphoreName);
        ParameterValidation.ValidateHolderId(holderId);
        ParameterValidation.ValidateMetadata(metadata);
        await EnsureInitializedAsync(cancellationToken);

        try
        {
            await using var connection = new SqlConnection(options.ConnectionString);
            await connection.OpenAsync(cancellationToken);

            string metadataJson = JsonSerializer.Serialize(metadata);

            string sql = $@"
                UPDATE [{options.SchemaName}].[{options.TableName}]
                SET LastHeartbeat = TODATETIMEOFFSET(SYSUTCDATETIME(), 0), Metadata = @Metadata
                WHERE SemaphoreName = @SemaphoreName AND HolderId = @HolderId";

            await using var command = new SqlCommand(sql, connection);
            command.CommandTimeout = options.CommandTimeoutSeconds;
            command.Parameters.AddWithValue("@SemaphoreName", semaphoreName);
            command.Parameters.AddWithValue("@HolderId", holderId);
            command.Parameters.AddWithValue("@Metadata", metadataJson);

            int rowsAffected = await command.ExecuteNonQueryAsync(cancellationToken);
            return rowsAffected > 0;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error updating heartbeat for holder {HolderId} in semaphore {SemaphoreName}",
                holderId, semaphoreName);
            throw new SemaphoreProviderException("Failed to update heartbeat", ex);
        }
    }

    /// <inheritdoc />
    public async Task<int> GetCurrentCountAsync(
        string semaphoreName,
        TimeSpan slotTimeout,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateSemaphoreName(semaphoreName);
        ParameterValidation.ValidateSlotTimeout(slotTimeout);
        await EnsureInitializedAsync(cancellationToken);

        try
        {
            await using var connection = new SqlConnection(options.ConnectionString);
            await connection.OpenAsync(cancellationToken);

            string sql = $@"
                SELECT COUNT(1) FROM [{options.SchemaName}].[{options.TableName}]
                WHERE SemaphoreName = @SemaphoreName
                  AND LastHeartbeat >= DATEADD(millisecond, -@SlotTimeoutMs, TODATETIMEOFFSET(SYSUTCDATETIME(), 0))";

            await using var command = new SqlCommand(sql, connection);
            command.CommandTimeout = options.CommandTimeoutSeconds;
            command.Parameters.AddWithValue("@SemaphoreName", semaphoreName);
            command.Parameters.Add("@SlotTimeoutMs", SqlDbType.Int).Value = ToMilliseconds(slotTimeout);

            return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error getting current count for semaphore {SemaphoreName}", semaphoreName);
            throw new SemaphoreProviderException("Failed to get current count", ex);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SemaphoreHolder>> GetHoldersAsync(
        string semaphoreName,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateSemaphoreName(semaphoreName);
        await EnsureInitializedAsync(cancellationToken);

        try
        {
            await using var connection = new SqlConnection(options.ConnectionString);
            await connection.OpenAsync(cancellationToken);

            string sql = $@"
                SELECT HolderId, AcquiredAt, LastHeartbeat, Metadata,
                       {(hasFencingTokenColumn ? FencingTokenColumn : "CAST(NULL AS BIGINT)")} AS FencingToken
                FROM [{options.SchemaName}].[{options.TableName}]
                WHERE SemaphoreName = @SemaphoreName
                ORDER BY AcquiredAt";

            await using var command = new SqlCommand(sql, connection);
            command.CommandTimeout = options.CommandTimeoutSeconds;
            command.Parameters.AddWithValue("@SemaphoreName", semaphoreName);

            var holders = new List<SemaphoreHolder>();
            await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);

            while (await reader.ReadAsync(cancellationToken))
            {
                string holderId = reader.GetString(reader.GetOrdinal("HolderId"));
                DateTimeOffset acquiredAt = reader.GetDateTimeOffset(reader.GetOrdinal("AcquiredAt"));
                DateTimeOffset lastHeartbeat = reader.GetDateTimeOffset(reader.GetOrdinal("LastHeartbeat"));
                string metadataJson = reader.GetString(reader.GetOrdinal("Metadata"));
                int tokenOrdinal = reader.GetOrdinal("FencingToken");
                long? fencingToken = reader.IsDBNull(tokenOrdinal) ? null : reader.GetInt64(tokenOrdinal);

                Dictionary<string, string> metadata = string.IsNullOrEmpty(metadataJson)
                    ? new Dictionary<string, string>()
                    : JsonSerializer.Deserialize<Dictionary<string, string>>(metadataJson) ?? new Dictionary<string, string>();

                holders.Add(new SemaphoreHolder(holderId, acquiredAt, lastHeartbeat, metadata) { FencingToken = fencingToken });
            }

            return holders;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error getting holders for semaphore {SemaphoreName}", semaphoreName);
            throw new SemaphoreProviderException("Failed to get holders", ex);
        }
    }

    /// <inheritdoc />
    public async Task<bool> IsHoldingAsync(
        string semaphoreName,
        string holderId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ParameterValidation.ValidateSemaphoreName(semaphoreName);
        ParameterValidation.ValidateHolderId(holderId);
        await EnsureInitializedAsync(cancellationToken);

        try
        {
            await using var connection = new SqlConnection(options.ConnectionString);
            await connection.OpenAsync(cancellationToken);

            string sql = $@"
                SELECT COUNT(1) FROM [{options.SchemaName}].[{options.TableName}]
                WHERE SemaphoreName = @SemaphoreName AND HolderId = @HolderId";

            await using var command = new SqlCommand(sql, connection);
            command.CommandTimeout = options.CommandTimeoutSeconds;
            command.Parameters.AddWithValue("@SemaphoreName", semaphoreName);
            command.Parameters.AddWithValue("@HolderId", holderId);

            return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) > 0;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error checking if holder {HolderId} is holding semaphore {SemaphoreName}",
                holderId, semaphoreName);
            throw new SemaphoreProviderException("Failed to check holding status", ex);
        }
    }

    /// <inheritdoc />
    public async Task<bool> HealthCheckAsync(CancellationToken cancellationToken = default)
    {
        if (isDisposed)
            return false;

        try
        {
            await using var connection = new SqlConnection(options.ConnectionString);
            await connection.OpenAsync(cancellationToken);

            await using var command = new SqlCommand("SELECT 1", connection);
            command.CommandTimeout = options.CommandTimeoutSeconds;

            await command.ExecuteScalarAsync(cancellationToken);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Health check failed for SQL Server semaphore provider");
            return false;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (isDisposed) return;
        isDisposed = true;
        initializationLock.Dispose();
    }

    // The timeout is at most 1 day (see ParameterValidation), so it fits in an int. Round up so
    // that a timeout below 1 ms does not become 0.
    private static int ToMilliseconds(TimeSpan timeout) => (int)Math.Ceiling(timeout.TotalMilliseconds);

    private void ThrowIfDisposed()
    {
        if (isDisposed)
            throw new ObjectDisposedException(nameof(SqlServerSemaphoreProvider));
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (isInitialized)
            return;

        await initializationLock.WaitAsync(cancellationToken);
        try
        {
            if (isInitialized)
                return;

            if (options.AutoCreateTable)
                await CreateTableIfNotExistsAsync(cancellationToken);

            hasFencingTokenColumn = await EnsureFencingTokenColumnAsync(cancellationToken);

            isInitialized = true;
        }
        finally
        {
            initializationLock.Release();
        }
    }

    private async Task CreateTableIfNotExistsAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Use separate idempotent statements so a partial failure (e.g., table created but
            // index not yet) is recovered on the next initialisation without skipping the index.
            string tableName = options.TableName;
            string pkName = $"PK_{(tableName.Length > 125 ? tableName[..125] : tableName)}";
            string ixName = $"IX_{(tableName.Length > 97 ? tableName[..97] : tableName)}_SemaphoreName_LastHeartbeat";

            string sql = $@"
                IF OBJECT_ID(N'[{options.SchemaName}].[{tableName}]', N'U') IS NULL
                BEGIN
                    CREATE TABLE [{options.SchemaName}].[{tableName}] (
                        SemaphoreName NVARCHAR(255) NOT NULL,
                        HolderId NVARCHAR(255) NOT NULL,
                        AcquiredAt DATETIMEOFFSET NOT NULL,
                        LastHeartbeat DATETIMEOFFSET NOT NULL,
                        Metadata NVARCHAR(MAX) NULL,
                        {FencingTokenColumn} BIGINT IDENTITY(1,1) NOT NULL,
                        CONSTRAINT {pkName} PRIMARY KEY (SemaphoreName, HolderId)
                    );
                END

                IF NOT EXISTS (
                    SELECT 1 FROM sys.indexes
                    WHERE name = N'{ixName}'
                      AND object_id = OBJECT_ID(N'[{options.SchemaName}].[{tableName}]')
                )
                BEGIN
                    CREATE INDEX {ixName}
                        ON [{options.SchemaName}].[{tableName}] (SemaphoreName, LastHeartbeat);
                END";

            await SqlServerTableInitializer.CreateIfNotExistsAsync(
                options.ConnectionString,
                options.SchemaName,
                tableName,
                sql,
                options.CommandTimeoutSeconds,
                cancellationToken);

            logger.LogInformation("Semaphore holders table [{Schema}].[{Table}] created or verified",
                options.SchemaName, options.TableName);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating semaphore holders table [{Schema}].[{Table}]",
                options.SchemaName, options.TableName);
            throw new SemaphoreProviderException("Failed to create semaphore holders table", ex);
        }
    }

    /// <summary>
    /// Checks whether the holders table has the fencing token column. With
    /// <see cref="SqlServerSemaphoreOptions.AutoCreateTable"/> the column is added to a table that
    /// an earlier version created.
    /// </summary>
    /// <returns>True if the column exists; false if the provider must work without tokens.</returns>
    private async Task<bool> EnsureFencingTokenColumnAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (await FencingTokenColumnExistsAsync(cancellationToken))
                return true;

            if (!options.AutoCreateTable)
            {
                logger.LogInformation(
                    "Semaphore holders table [{Schema}].[{Table}] has no {Column} column. Fencing tokens are not available",
                    options.SchemaName, options.TableName, FencingTokenColumn);
                return false;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Do not continue with a guess: the result is kept for the lifetime of the provider.
            // The next call runs the initialization again.
            throw new SemaphoreProviderException("Failed to check the semaphore holders table for the fencing token column", ex);
        }

        try
        {
            // An identity column can be added to a table that has rows: the existing rows get
            // values. Rows that an earlier version of this library inserts later also get a value,
            // because its INSERT statements have an explicit column list.
            string sql = $@"
                IF OBJECT_ID(N'[{options.SchemaName}].[{options.TableName}]', N'U') IS NOT NULL
                   AND COL_LENGTH(N'[{options.SchemaName}].[{options.TableName}]', N'{FencingTokenColumn}') IS NULL
                BEGIN
                    ALTER TABLE [{options.SchemaName}].[{options.TableName}]
                        ADD {FencingTokenColumn} BIGINT IDENTITY(1,1) NOT NULL;
                END";

            await SqlServerTableInitializer.CreateIfNotExistsAsync(
                options.ConnectionString,
                options.SchemaName,
                options.TableName,
                sql,
                options.CommandTimeoutSeconds,
                cancellationToken);

            return await FencingTokenColumnExistsAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // An existing store must continue to work when the account is not permitted to change
            // the table. Without the column the provider gives no fencing token.
            logger.LogWarning(ex,
                "Could not add the {Column} column to [{Schema}].[{Table}]. Fencing tokens are not available",
                FencingTokenColumn, options.SchemaName, options.TableName);
            return false;
        }
    }

    private async Task<bool> FencingTokenColumnExistsAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(options.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        // The column gives correct tokens only if it is an identity column.
        string sql = $@"
            SELECT COLUMNPROPERTY(OBJECT_ID(N'[{options.SchemaName}].[{options.TableName}]', N'U'), N'{FencingTokenColumn}', 'IsIdentity')";

        await using var command = new SqlCommand(sql, connection);
        command.CommandTimeout = options.CommandTimeoutSeconds;

        object? result = await command.ExecuteScalarAsync(cancellationToken);
        return result is not null and not DBNull && Convert.ToInt32(result) == 1;
    }
}
