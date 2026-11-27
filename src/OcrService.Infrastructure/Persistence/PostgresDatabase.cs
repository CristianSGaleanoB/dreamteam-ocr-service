using Npgsql;
using Microsoft.Extensions.Logging;
using OcrService.Application.Configuration;
using OcrService.Application.Jobs;

namespace OcrService.Infrastructure.Persistence;

/// <summary>Owns bounded connections and transaction boundaries for the service's PostgreSQL state.</summary>
public sealed class PostgresDatabase
{
    /// <summary>Validated private connection configuration; never emitted by this adapter.</summary>
    private readonly string connectionString;
    /// <summary>Optional observer receiving only safe storage failure kinds.</summary>
    private readonly ILogger<PostgresDatabase>? logger;
    /// <summary>Configured duration used when acquiring or renewing job ownership.</summary>
    public int LeaseDurationSeconds { get; }
    /// <summary>Maximum rows accepted by bounded outbox/checkpoint queries.</summary>
    public int MaximumOutboxBatch { get; }

    /// <summary>Validates database settings and constructs a bounded connection configuration without opening a connection.</summary>
    /// <param name="options">PostgreSQL connection, transaction, pool and lease settings.</param>
    /// <param name="logger">Structured logger used for payload-free processing and failure observations.</param>
    /// <exception cref="ArgumentException">Connection settings or finite database limits are invalid.</exception>
    public PostgresDatabase(DatabaseOptions options, ILogger<PostgresDatabase>? logger = null)
    {
        if (!IsValid(options)) throw new ArgumentException("Invalid OCR database configuration.");
        var builder = new NpgsqlConnectionStringBuilder(options.ConnectionString)
        {
            CommandTimeout = options.CommandTimeoutSeconds, Timeout = options.ConnectionTimeoutSeconds,
            MaxPoolSize = options.MaximumPoolSize, IncludeErrorDetail = false, PersistSecurityInfo = false,
            ApplicationName = "sd6-ocr-svc4"
        };
        connectionString = builder.ConnectionString;
        this.logger = logger;
        LeaseDurationSeconds = options.LeaseDurationSeconds;
        MaximumOutboxBatch = options.MaximumOutboxBatch;
    }

    /// <summary>Requires finite connection limits and verified TLS, except the explicit isolated synthetic plaintext path.</summary>
    /// <param name="options">PostgreSQL connection, transaction, pool and lease settings.</param>
    /// <returns>True when the documented configuration constraints hold without external service qualification.</returns>
    public static bool IsValid(DatabaseOptions options)
    {
        if (!options.HasValidLimits()) return false;
        try
        {
            var builder = new NpgsqlConnectionStringBuilder(options.ConnectionString);
            return !string.IsNullOrWhiteSpace(builder.Host) && !string.IsNullOrWhiteSpace(builder.Database) &&
                !string.IsNullOrWhiteSpace(builder.Username) && !builder.IncludeErrorDetail &&
                (builder.SslMode == SslMode.VerifyFull ||
                    options.AllowUnencryptedIsolatedDatabase && builder.SslMode == SslMode.Disable);
        }
        catch (ArgumentException) { return false; }
    }

    /// <summary>Readiness probe: a non-mutating round trip with the runtime role. Failures surface
    /// only as <see cref="OcrStorageException"/> kinds, never provider details.</summary>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    public Task PingAsync(CancellationToken cancellationToken) => ReadAsync(async (connection, ct) =>
    {
        await using var command = Command(connection, null, "SELECT 1");
        return await command.ExecuteScalarAsync(ct);
    }, cancellationToken);

    /// <summary>Runs a read on a bounded owned connection and maps provider errors to safe storage classifications.</summary>
    /// <param name="action">Read operation executed on the owned open connection with the supplied cancellation token.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <typeparam name="T">Result type returned by the owned boundary.</typeparam>
    /// <returns>A task yielding the value returned by the operation executed inside this owned boundary.</returns>
    /// <exception cref="OcrStorageException">PostgreSQL or connection failure is mapped to a safe storage classification.</exception>
    /// <exception cref="OperationCanceledException">The supplied cancellation token cancels connection acquisition or the read.</exception>
    internal async Task<T> ReadAsync<T>(Func<NpgsqlConnection, CancellationToken, Task<T>> action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(ct);
            return await action(connection, ct);
        }
        catch (PostgresException error) { throw Report(Failure(error).Kind); }
        catch (NpgsqlException) { throw Report(StorageFailureKind.Unavailable); }
    }

    /// <summary>Runs an operation and commit in one owned transaction, preserving uncertain commit knowledge.</summary>
    /// <remarks>The action runs before commit; cancellation before commit does not claim success. A connection failure or cancellation during commit becomes OutcomeUnknown, requiring a durable reread by original identity. This adapter does not blindly replay the action.</remarks>
    /// <param name="action">State change executed inside the owned transaction before its single commit attempt.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <typeparam name="T">Result type returned by the owned boundary.</typeparam>
    /// <returns>A task yielding the value returned by the operation executed inside this owned boundary.</returns>
    /// <exception cref="OcrStorageException">The transaction fails, or commit acceptance becomes uncertain and requires a durable reread.</exception>
    /// <exception cref="OperationCanceledException">Cancellation is observed before commit begins.</exception>
    internal async Task<T> WriteAsync<T>(Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task<T>> action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var committing = false;
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            var result = await action(connection, transaction, ct);
            ct.ThrowIfCancellationRequested();
            committing = true;
            await transaction.CommitAsync(ct);
            return result;
        }
        catch (PostgresException error) when (committing &&
            (error.SqlState.StartsWith("08", StringComparison.Ordinal) || error.SqlState is
                PostgresErrorCodes.AdminShutdown or PostgresErrorCodes.CrashShutdown))
        {
            throw Report(StorageFailureKind.OutcomeUnknown);
        }
        catch (PostgresException error) { throw Report(Failure(error).Kind); }
        catch (NpgsqlException)
        {
            throw Report(committing ? StorageFailureKind.OutcomeUnknown : StorageFailureKind.Unavailable);
        }
        catch (OperationCanceledException) when (committing)
        {
            throw Report(StorageFailureKind.OutcomeUnknown);
        }
    }

    /// <summary>Logs only the safe failure kind and creates the boundary exception.</summary>
    /// <param name="kind">Safe PostgreSQL failure classification.</param>
    /// <returns>A safe storage failure classification without provider details.</returns>
    private OcrStorageException Report(StorageFailureKind kind)
    {
        logger?.LogWarning("OCR persistence operation failed with {StorageFailureKind}", kind);
        return new(kind);
    }

    /// <summary>Maps PostgreSQL SQLSTATE values to retryable, unavailable or rejected storage classifications.</summary>
    /// <param name="error">Provider exception inspected only for safe classification.</param>
    /// <returns>A safe storage failure classification without provider details.</returns>
    internal static OcrStorageException Failure(PostgresException error) => new(error.SqlState switch
    {
        PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected => StorageFailureKind.RetryableTransaction,
        PostgresErrorCodes.AdminShutdown or PostgresErrorCodes.CrashShutdown or PostgresErrorCodes.CannotConnectNow => StorageFailureKind.Unavailable,
        _ => StorageFailureKind.Rejected
    });

    /// <summary>Builds a parameterized command attached to the caller's connection and optional transaction.</summary>
    /// <param name="connection">Open PostgreSQL connection owned by the enclosing operation.</param>
    /// <param name="transaction">Caller-owned transaction containing the related state changes.</param>
    /// <param name="sql">Fixed parameterized statement owned by this adapter.</param>
    /// <param name="parameters">Named bound values; callers do not interpolate event content into SQL.</param>
    /// <returns>A parameterized command whose lifetime belongs to the caller.</returns>
    internal static NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql,
        params (string Name, object Value)[] parameters)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command;
    }
}
