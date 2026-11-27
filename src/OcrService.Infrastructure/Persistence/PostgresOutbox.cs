using OcrService.Application.Configuration;
using OcrService.Application.Jobs;

namespace OcrService.Infrastructure.Persistence;

/// <summary>Reads terminal outcomes committed with jobs and records confirmed broker publication.</summary>
/// <remarks>Broker publication and this confirmation are separate operations. Failure between them can cause the same event to be appended again; consumers must deduplicate by retained identity. There is no exactly-once delivery guarantee.</remarks>
public sealed class PostgresOutbox : IOutbox
{
    /// <summary>Service-owned database boundary shared with terminal job completion.</summary>
    private readonly PostgresDatabase database;
    /// <summary>Binds the outbox reader/confirmation adapter to bounded database configuration.</summary>
    /// <param name="options">PostgreSQL connection, transaction, pool and lease settings.</param>
    public PostgresOutbox(DatabaseOptions options) : this(new PostgresDatabase(options)) { }
    /// <summary>Binds the outbox reader/confirmation adapter to bounded database configuration.</summary>
    /// <param name="database">Service-owned PostgreSQL connection and transaction boundary.</param>
    public PostgresOutbox(PostgresDatabase database) => this.database = database;

    /// <summary>Returns a finite creation-ordered batch of unpublished immutable outcomes.</summary>
    /// <param name="limit">Maximum records to return.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding a bounded creation-ordered batch of committed outcomes awaiting publication confirmation.</returns>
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

    /// <summary>Idempotently sets publication time after the caller confirms a broker append.</summary>
    /// <param name="eventId">Stable event identity used for confirmation or quarantine.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding true when the identified outbox row exists and publication time is recorded.</returns>
    public Task<bool> ConfirmPublishedAsync(Guid eventId, CancellationToken cancellationToken = default) =>
        database.WriteAsync(async (connection, transaction, ct) =>
        {
            await using var command = PostgresDatabase.Command(connection, transaction, """
                UPDATE ocr_service.outbox SET published_at=COALESCE(published_at,clock_timestamp()) WHERE event_id=@event
                """, ("event", eventId));
            return await command.ExecuteNonQueryAsync(ct) == 1;
        }, cancellationToken);
}
