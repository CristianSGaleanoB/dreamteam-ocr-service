using OcrService.Application.Jobs;

namespace OcrService.Infrastructure.Persistence;

/// <summary>Read-only diagnostic query over the service's own job table. It opens no transaction,
/// takes no row lock and never touches leases, the outbox or event identities.</summary>
public sealed class PostgresJobStatusReader(PostgresDatabase database) : IJobStatusReader
{
    public Task<JobStatusRecord?> ReadLatestAsync(Guid requestId, CancellationToken cancellationToken) =>
        database.ReadAsync(async (connection, ct) =>
        {
            await using var command = PostgresDatabase.Command(connection, null, """
                SELECT generation,request_body,state,outcome_body,created_at,updated_at FROM ocr_service.jobs
                WHERE request_id=@id ORDER BY generation DESC LIMIT 1
                """, ("id", requestId));
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            var state = reader.GetString(2) switch
            {
                "pending" => JobState.Pending, "leased" => JobState.Leased, "completed" => JobState.Completed,
                _ => throw new InvalidDataException("Invalid OCR job state.")
            };
            return new JobStatusRecord(new(requestId, reader.GetInt64(0)), reader.GetString(1), state,
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetFieldValue<DateTimeOffset>(4),
                reader.GetFieldValue<DateTimeOffset>(5));
        }, cancellationToken);
}
