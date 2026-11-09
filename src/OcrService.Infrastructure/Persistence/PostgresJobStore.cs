using Npgsql;
using OcrService.Application.Configuration;
using OcrService.Application.Jobs;
using PaperlessAcl.Contracts;

namespace OcrService.Infrastructure.Persistence;

public sealed class PostgresJobStore : IJobStore
{
    private readonly PostgresDatabase database;
    private readonly IJobEventContracts contracts;
    public PostgresJobStore(DatabaseOptions options, EventContracts contracts) : this(new PostgresDatabase(options), contracts) { }
    public PostgresJobStore(PostgresDatabase database, EventContracts contracts)
        : this(database, new SyntheticJobEventContracts(contracts)) { }
    public PostgresJobStore(PostgresDatabase database, IJobEventContracts contracts)
    { this.database = database; this.contracts = contracts; }

    public async Task<AdmissionResult> AdmitAsync(string requestBody, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var request = contracts.ReadRequest(requestBody);
        var fingerprint = request.Fingerprint;
        var key = request.Job;
        try
        {
            return await database.WriteAsync(async (connection, transaction, ct) =>
            {
                if (!await RegisterEvent(connection, transaction, request, fingerprint, ct)) throw new IdentityConflict();
                await using var insert = PostgresDatabase.Command(connection, transaction, """
                    INSERT INTO ocr_service.jobs(request_id,generation,request_body,fingerprint)
                    VALUES (@id,@generation,@body,@fingerprint) ON CONFLICT DO NOTHING
                    """, ("id", key.RequestId), ("generation", key.Generation), ("body", requestBody), ("fingerprint", fingerprint));
                var inserted = await insert.ExecuteNonQueryAsync(ct) == 1;
                var stored = (await Read(connection, transaction, key, ct))!;
                if (contracts.ReadRequest(stored.RequestBody).Fingerprint != fingerprint) throw new IdentityConflict();
                return new AdmissionResult(inserted ? AdmissionDisposition.Admitted : AdmissionDisposition.Duplicate, stored);
            }, cancellationToken);
        }
        catch (IdentityConflict) { return new(AdmissionDisposition.Conflict, null); }
    }

    public Task<JobSnapshot?> ReadAsync(JobKey key, CancellationToken cancellationToken = default)
    {
        ValidateKey(key);
        return database.ReadAsync((connection, ct) => Read(connection, null, key, ct), cancellationToken);
    }

    public Task<ExecutionLease?> TryAcquireAsync(JobKey key, string owner, CancellationToken cancellationToken = default)
    {
        ValidateKey(key);
        if (string.IsNullOrWhiteSpace(owner) || owner.Length > 128) throw new ArgumentException("Invalid lease owner.");
        return database.WriteAsync(async (connection, transaction, ct) =>
        {
            await using var command = PostgresDatabase.Command(connection, transaction, """
                WITH candidate AS (
                    SELECT request_id,generation FROM ocr_service.jobs
                    WHERE request_id=@id AND generation=@generation AND
                        (state='pending' OR state='leased' AND lease_until <= clock_timestamp())
                    FOR UPDATE SKIP LOCKED
                )
                UPDATE ocr_service.jobs j SET state='leased',lease_token=@token,lease_owner=@owner,
                    lease_until=clock_timestamp()+make_interval(secs => @seconds),revision=revision+1,updated_at=clock_timestamp()
                FROM candidate c WHERE j.request_id=c.request_id AND j.generation=c.generation
                RETURNING j.lease_token,j.lease_owner,j.lease_until,j.revision
                """, ("id", key.RequestId), ("generation", key.Generation), ("token", Guid.NewGuid()),
                ("owner", owner), ("seconds", database.LeaseDurationSeconds));
            await using var reader = await command.ExecuteReaderAsync(ct);
            return await reader.ReadAsync(ct) ? Lease(reader, key) : null;
        }, cancellationToken);
    }

    public Task<ExecutionLease?> RenewAsync(ExecutionLease lease, CancellationToken cancellationToken = default)
    {
        ValidateKey(lease.Job);
        return database.WriteAsync(async (connection, transaction, ct) =>
        {
            await using var command = PostgresDatabase.Command(connection, transaction, """
                UPDATE ocr_service.jobs SET lease_until=clock_timestamp()+make_interval(secs => @seconds),
                    revision=revision+1,updated_at=clock_timestamp()
                WHERE request_id=@id AND generation=@generation AND state='leased'
                    AND lease_token=@token AND lease_owner=@owner AND lease_until > clock_timestamp()
                RETURNING lease_token,lease_owner,lease_until,revision
                """, ("id", lease.Job.RequestId), ("generation", lease.Job.Generation), ("token", lease.Token),
                ("owner", lease.Owner), ("seconds", database.LeaseDurationSeconds));
            await using var reader = await command.ExecuteReaderAsync(ct);
            return await reader.ReadAsync(ct) ? Lease(reader, lease.Job) : null;
        }, cancellationToken);
    }

    public async Task<CompletionDisposition> CompleteAsync(ExecutionLease lease, string outcomeBody, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateKey(lease.Job);
        var outcome = contracts.ReadOutcome(outcomeBody);
        var fingerprint = outcome.Fingerprint;
        try
        {
            return await database.WriteAsync(async (connection, transaction, ct) =>
            {
                var job = await Read(connection, transaction, lease.Job, ct, forUpdate: true);
                if (job is null) return CompletionDisposition.LeaseLost;
                contracts.ValidateBinding(job.RequestBody, outcomeBody);
                if (job.State == JobState.Completed)
                    return contracts.ReadOutcome(job.OutcomeBody!).Fingerprint == fingerprint
                        ? CompletionDisposition.Duplicate : CompletionDisposition.Conflict;
                await using var owned = PostgresDatabase.Command(connection, transaction, """
                    SELECT EXISTS(SELECT 1 FROM ocr_service.jobs WHERE request_id=@id AND generation=@generation
                        AND state='leased' AND lease_token=@token AND lease_owner=@owner AND lease_until > clock_timestamp())
                    """, ("id", lease.Job.RequestId), ("generation", lease.Job.Generation), ("token", lease.Token), ("owner", lease.Owner));
                if (!(bool)(await owned.ExecuteScalarAsync(ct))!) return CompletionDisposition.LeaseLost;
                if (!await RegisterEvent(connection, transaction, outcome, fingerprint, ct)) throw new IdentityConflict();
                await using var outbox = PostgresDatabase.Command(connection, transaction, """
                    INSERT INTO ocr_service.outbox(event_id,request_id,generation,body) VALUES (@event,@id,@generation,@body)
                    """, ("event", outcome.EventId), ("id", lease.Job.RequestId),
                    ("generation", lease.Job.Generation), ("body", outcomeBody));
                await outbox.ExecuteNonQueryAsync(ct);
                await using var complete = PostgresDatabase.Command(connection, transaction, """
                    UPDATE ocr_service.jobs SET state='completed',outcome_body=@body,outcome_fingerprint=@fingerprint,
                        outcome_event_id=@event,lease_token=NULL,lease_owner=NULL,lease_until=NULL,
                        revision=revision+1,updated_at=clock_timestamp() WHERE request_id=@id AND generation=@generation
                            AND lease_token=@token AND lease_owner=@owner AND lease_until > clock_timestamp()
                    """, ("body", outcomeBody), ("fingerprint", fingerprint), ("event", outcome.EventId),
                    ("id", lease.Job.RequestId), ("generation", lease.Job.Generation), ("token", lease.Token), ("owner", lease.Owner));
                if (await complete.ExecuteNonQueryAsync(ct) != 1) throw new LostLease();
                return CompletionDisposition.Completed;
            }, cancellationToken);
        }
        catch (IdentityConflict) { return CompletionDisposition.Conflict; }
        catch (LostLease) { return CompletionDisposition.LeaseLost; }
    }

    private static async Task<bool> RegisterEvent(NpgsqlConnection connection, NpgsqlTransaction transaction,
        JobEventIdentity value, string fingerprint, CancellationToken ct)
    {
        await using var insert = PostgresDatabase.Command(connection, transaction, """
            INSERT INTO ocr_service.event_identities(event_id,fingerprint) VALUES (@event,@fingerprint) ON CONFLICT DO NOTHING
            """, ("event", value.EventId), ("fingerprint", fingerprint));
        await insert.ExecuteNonQueryAsync(ct);
        await using var read = PostgresDatabase.Command(connection, transaction,
            "SELECT fingerprint FROM ocr_service.event_identities WHERE event_id=@event", ("event", value.EventId));
        return (string)(await read.ExecuteScalarAsync(ct))! == fingerprint;
    }

    private static async Task<JobSnapshot?> Read(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        JobKey key, CancellationToken ct, bool forUpdate = false)
    {
        await using var command = PostgresDatabase.Command(connection, transaction, """
            SELECT request_body,state,revision,lease_token,lease_owner,lease_until,outcome_body,created_at
            FROM ocr_service.jobs WHERE request_id=@id AND generation=@generation
            """ + (forUpdate ? " FOR UPDATE" : ""), ("id", key.RequestId), ("generation", key.Generation));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var state = reader.GetString(1) switch
        {
            "pending" => JobState.Pending, "leased" => JobState.Leased, "completed" => JobState.Completed,
            _ => throw new InvalidDataException("Invalid OCR job state.")
        };
        return new(key, reader.GetString(0), state, reader.GetInt64(2), reader.IsDBNull(3) ? null :
            new(key, reader.GetGuid(3), reader.GetString(4), reader.GetFieldValue<DateTimeOffset>(5), reader.GetInt64(2)),
            reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetFieldValue<DateTimeOffset>(7));
    }

    private static ExecutionLease Lease(NpgsqlDataReader reader, JobKey key) =>
        new(key, reader.GetGuid(0), reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2), reader.GetInt64(3));
    private static void ValidateKey(JobKey key)
    {
        if (key.Generation is < 1 or > 9007199254740991) throw new ArgumentOutOfRangeException(nameof(key));
    }
    private sealed class IdentityConflict : Exception;
    private sealed class LostLease : Exception;
}
