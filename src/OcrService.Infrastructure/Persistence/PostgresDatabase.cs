using Npgsql;
using Microsoft.Extensions.Logging;
using OcrService.Application.Configuration;
using OcrService.Application.Jobs;

namespace OcrService.Infrastructure.Persistence;

public sealed class PostgresDatabase
{
    private readonly string connectionString;
    private readonly ILogger<PostgresDatabase>? logger;
    public int LeaseDurationSeconds { get; }
    public int MaximumOutboxBatch { get; }

    public PostgresDatabase(DatabaseOptions options, ILogger<PostgresDatabase>? logger = null)
    {
        if (!IsValid(options)) throw new ArgumentException("Invalid isolated OCR database configuration.");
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
    public Task PingAsync(CancellationToken cancellationToken) => ReadAsync(async (connection, ct) =>
    {
        await using var command = Command(connection, null, "SELECT 1");
        return await command.ExecuteScalarAsync(ct);
    }, cancellationToken);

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

    private OcrStorageException Report(StorageFailureKind kind)
    {
        logger?.LogWarning("OCR persistence operation failed with {StorageFailureKind}", kind);
        return new(kind);
    }

    internal static OcrStorageException Failure(PostgresException error) => new(error.SqlState switch
    {
        PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected => StorageFailureKind.RetryableTransaction,
        PostgresErrorCodes.AdminShutdown or PostgresErrorCodes.CrashShutdown or PostgresErrorCodes.CannotConnectNow => StorageFailureKind.Unavailable,
        _ => StorageFailureKind.Rejected
    });

    internal static NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql,
        params (string Name, object Value)[] parameters)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command;
    }
}
