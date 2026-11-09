using OcrService.Application.Configuration;
using OcrService.Application.Jobs;

namespace OcrService.Infrastructure.Persistence;

public sealed class PostgresOutbox : IOutbox
{
    private readonly PostgresDatabase database;
    public PostgresOutbox(DatabaseOptions options) : this(new PostgresDatabase(options)) { }
    public PostgresOutbox(PostgresDatabase database) => this.database = database;

    public Task<IReadOnlyList<PendingOutcome>> ReadPendingAsync(int limit, CancellationToken cancellationToken = default)
    {
        if (limit < 1 || limit > database.MaximumOutboxBatch) throw new ArgumentOutOfRangeException(nameof(limit));
        return database.ReadAsync<IReadOnlyList<PendingOutcome>>(async (connection, ct) =>
        {
            await using var command = PostgresDatabase.Command(connection, null, """
                SELECT request_id,generation,event_id,body FROM ocr_service.outbox
                WHERE published_at IS NULL ORDER BY created_at,event_id LIMIT @limit
                """, ("limit", limit));
            await using var reader = await command.ExecuteReaderAsync(ct);
            var entries = new List<PendingOutcome>();
            while (await reader.ReadAsync(ct))
                entries.Add(new(new(reader.GetGuid(0), reader.GetInt64(1)), reader.GetGuid(2), reader.GetString(3)));
            return entries;
        }, cancellationToken);
    }

    public Task<bool> ConfirmPublishedAsync(Guid eventId, CancellationToken cancellationToken = default) =>
        database.WriteAsync(async (connection, transaction, ct) =>
        {
            await using var command = PostgresDatabase.Command(connection, transaction, """
                UPDATE ocr_service.outbox SET published_at=COALESCE(published_at,clock_timestamp()) WHERE event_id=@event
                """, ("event", eventId));
            return await command.ExecuteNonQueryAsync(ct) == 1;
        }, cancellationToken);
}
