using System.Security.Cryptography;
using System.Text;
using OcrService.Application.Configuration;
using OcrService.Application.Providers;
using OcrService.Infrastructure.Persistence;

namespace OcrService.Infrastructure.Engines.AzureDocumentIntelligence;

public interface ICloudRequestGate
{
    Task<DateTimeOffset?> ReserveAsync(ProviderExecutionSnapshot execution, bool submission, CancellationToken ct);
    Task ObserveAsync(AzureCallResult result, CancellationToken ct);
}

/// <summary>Resource-wide persisted pacing and credential latch. No database transaction spans HTTP I/O.</summary>
public sealed class CloudRequestGate(PostgresDatabase database, AzureDocumentIntelligenceOptions azure, CloudExecutionOptions options) : ICloudRequestGate
{
    private readonly string key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(azure.Endpoint)));

    public Task<DateTimeOffset?> ReserveAsync(ProviderExecutionSnapshot execution, bool submission, CancellationToken ct) =>
        database.WriteAsync<DateTimeOffset?>(async (connection, transaction, token) =>
        {
            await using (var initialize = PostgresDatabase.Command(connection, transaction, """
                INSERT INTO ocr_service.provider_rate(resource_key,next_submit_at,next_read_at,credential_revision)
                VALUES (@key,clock_timestamp(),clock_timestamp(),@credential) ON CONFLICT DO NOTHING
                """, ("key", key), ("credential", options.CredentialRevision))) await initialize.ExecuteNonQueryAsync(token);
            DateTimeOffset now, due; bool blocked;
            await using (var select = PostgresDatabase.Command(connection, transaction, """
                SELECT clock_timestamp(),CASE WHEN @submit THEN next_submit_at ELSE next_read_at END,
                    authentication_blocked AND credential_revision >= @credential
                FROM ocr_service.provider_rate WHERE resource_key=@key FOR UPDATE
                """, ("key", key), ("submit", submission), ("credential", options.CredentialRevision)))
            await using (var reader = await select.ExecuteReaderAsync(token))
            {
                if (!await reader.ReadAsync(token)) throw new InvalidDataException("Provider rate state is unavailable.");
                now = reader.GetFieldValue<DateTimeOffset>(0); due = reader.GetFieldValue<DateTimeOffset>(1); blocked = reader.GetBoolean(2);
            }
            if (blocked) return Min(now.AddSeconds(options.MaximumBackoffSeconds), execution.Deadline);
            if (due > now) return due < execution.Deadline ? due : execution.Deadline;
            if (submission)
            {
                await using var count = PostgresDatabase.Command(connection, transaction, """
                    SELECT count(*) FROM ocr_service.provider_executions
                    WHERE binding_json::jsonb->>'ResourceAlias' = @alias
                        AND phase IN ('submission_reserved','submitted','retrieving','submission_unknown')
                    """, ("alias", azure.ResourceAlias));
                if ((long)(await count.ExecuteScalarAsync(token))! >= options.MaximumInFlightOperations)
                    return Min(now.AddSeconds(options.PollIntervalSeconds), execution.Deadline);
            }
            await using var update = PostgresDatabase.Command(connection, transaction, """
                UPDATE ocr_service.provider_rate SET
                    next_submit_at=CASE WHEN @submit THEN clock_timestamp()+make_interval(secs => @interval) ELSE next_submit_at END,
                    next_read_at=CASE WHEN NOT @submit THEN clock_timestamp()+make_interval(secs => @interval) ELSE next_read_at END,
                    authentication_blocked=CASE WHEN credential_revision < @credential THEN false ELSE authentication_blocked END,
                    credential_revision=GREATEST(credential_revision,@credential) WHERE resource_key=@key
                """, ("key", key), ("submit", submission), ("credential", options.CredentialRevision),
                ("interval", submission ? options.SubmissionIntervalSeconds : options.ReadIntervalSeconds));
            await update.ExecuteNonQueryAsync(token);
            return null;
        }, ct);

    public Task ObserveAsync(AzureCallResult result, CancellationToken ct) => database.WriteAsync(async (connection, transaction, token) =>
    {
        var delay = result.RetryAfter?.TotalSeconds ?? (result.Failure is AzureFailureKind.Network or AzureFailureKind.Timeout or AzureFailureKind.ProviderUnavailable
            ? options.InitialBackoffSeconds : 0);
        await using var update = PostgresDatabase.Command(connection, transaction, """
            UPDATE ocr_service.provider_rate SET
                next_submit_at=GREATEST(next_submit_at,clock_timestamp()+make_interval(secs => @delay)),
                next_read_at=GREATEST(next_read_at,clock_timestamp()+make_interval(secs => @delay)),
                authentication_blocked=authentication_blocked OR @blocked WHERE resource_key=@key
            """, ("key", key), ("delay", delay), ("blocked", result.Failure is AzureFailureKind.Authentication or AzureFailureKind.Authorization));
        await update.ExecuteNonQueryAsync(token); return true;
    }, ct);

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
}
