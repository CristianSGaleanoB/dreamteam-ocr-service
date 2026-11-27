using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;
using OcrService.Application.Jobs;
using OcrService.Application.Providers;

namespace OcrService.Infrastructure.Persistence;

/// <summary>Persists lease-fenced cloud identity, budgets and immutable payloads separately from shared job/outbox state.</summary>
/// <remarks>The migration guards maintain aggregate reservation and payload accounting. Expected revisions and live lease tokens fence state changes; counters cannot decrease and a saved remote operation cannot be replaced. Uncertain submission sets RequiresReview, preventing automatic progress or cleanup. Cleanup never deletes public artifacts.</remarks>
/// <param name="database">Service-owned PostgreSQL connection and transaction boundary.</param>
/// <param name="contracts">Validated event-contract boundary.</param>
/// <param name="cleanupVerifier">Positive terminal-artifact proof required before checkpoint deletion; absence retains content.</param>
public sealed class PostgresProviderExecutionStore(PostgresDatabase database, IJobEventContracts contracts,
    IProviderCheckpointCleanupVerifier? cleanupVerifier = null) : IProviderExecutionStore
{
    /// <summary>Transaction boundary for service-owned checkpoint and job rows.</summary>
    private readonly PostgresDatabase database = database;
    /// <summary>Event identity validator used to bind checkpoints to the immutable admitted request.</summary>
    private readonly IJobEventContracts contracts = contracts;
    /// <summary>Locks the live job, validates its saved provider policy and atomically reserves checkpoint capacity.</summary>
    /// <param name="lease">Live fenced execution ownership for the request generation.</param>
    /// <param name="binding">Immutable provider, resource, model and API identity.</param>
    /// <param name="limits">Retained maximum submission attempts, status calls and read failures.</param>
    /// <param name="reservationBytes">Checkpoint capacity reserved before execution, in bytes.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the fenced write disposition and retained execution snapshot when available.</returns>
    public async Task<ProviderWriteResult> BeginAsync(ExecutionLease lease, ProviderExecutionBinding binding,
        ProviderExecutionLimits limits, long reservationBytes, CancellationToken cancellationToken = default)
    {
        ValidateBinding(binding, limits);
        if (reservationBytes <= 0) throw new ArgumentOutOfRangeException(nameof(reservationBytes));
        return await Write(async (connection, transaction, ct) =>
        {
            var request = await LockOwnedJob(connection, transaction, lease, ct);
            if (request is null) return new(ProviderWriteDisposition.LeaseLost);
            var existing = await Read(connection, transaction, lease.Job, ct);
            if (existing is not null)
                return new(existing.Binding == binding && existing.Limits == limits && existing.ReservedBytes == reservationBytes
                    ? ProviderWriteDisposition.Duplicate : ProviderWriteDisposition.Conflict, existing);
            var identity = contracts.ReadRequest(request.Body);
            using var document = JsonDocument.Parse(request.Body);
            var snapshot = document.RootElement.GetProperty("snapshot");
            if (!snapshot.TryGetProperty("execution_policy", out var policy) ||
                policy.GetProperty("provider_id").GetString() != binding.Policy.ProviderId ||
                policy.GetProperty("revision").GetInt32() != binding.Policy.Revision ||
                policy.GetProperty("manifest_digest").GetString() != binding.Policy.ManifestDigest ||
                snapshot.GetProperty("engine_manifest").GetProperty("digest").GetString() != binding.Policy.EngineManifestDigest ||
                identity.Job != lease.Job || identity.Fingerprint != request.Fingerprint)
                return new(ProviderWriteDisposition.Conflict);
            var deadline = request.Created.AddSeconds(document.RootElement.GetProperty("payload").GetProperty("deadline_seconds").GetInt32());
            await using var capacity = PostgresDatabase.Command(connection, transaction, """
                SELECT maximum_bytes-reserved_bytes,maximum_execution_bytes,maximum_payload_bytes
                FROM ocr_service.checkpoint_capacity WHERE singleton
                """);
            int maximumPayload;
            await using (var reader = await capacity.ExecuteReaderAsync(ct))
            {
                if (!await reader.ReadAsync(ct) || reservationBytes > reader.GetInt64(0) || reservationBytes > reader.GetInt64(1))
                    return new(ProviderWriteDisposition.CapacityUnavailable);
                maximumPayload = (int)Math.Min(reservationBytes, reader.GetInt32(2));
            }
            var progress = new ProviderProgress(ProviderExecutionPhase.Preparing, request.Now > deadline ? deadline : request.Now);
            var holder = lease.Job.RequestId.ToString("N") + "-" + lease.Job.Generation;
            await using var insert = PostgresDatabase.Command(connection, transaction, """
                INSERT INTO ocr_service.provider_executions(request_id,generation,binding_json,limits_json,request_fingerprint,
                    deadline_at,next_due_at,phase,progress_json,reservation_bytes,reservation_limit_bytes,payload_limit_bytes,processing_holder,producer_holder)
                VALUES (@id,@generation,@binding,@limits,@fingerprint,@deadline,@due,'preparing',@progress,@bytes,@bytes,@payload,@processing,@producer)
                """, ("id", lease.Job.RequestId), ("generation", lease.Job.Generation), ("binding", JsonSerializer.Serialize(binding)),
                ("limits", JsonSerializer.Serialize(limits)), ("fingerprint", identity.Fingerprint), ("deadline", deadline),
                ("due", progress.NextDueAt), ("progress", Serialize(progress)), ("bytes", reservationBytes),
                ("payload", maximumPayload), ("processing", "cloud-in-" + holder), ("producer", "cloud-out-" + holder));
            await insert.ExecuteNonQueryAsync(ct);
            await CheckFence(connection, transaction, lease, ct);
            return new(ProviderWriteDisposition.Applied, await Read(connection, transaction, lease.Job, ct));
        }, cancellationToken);
    }

    /// <summary>Reads a provider snapshot under a row-locking transaction for consistent checkpoint state.</summary>
    /// <param name="job">Exact durable request identifier and attempt generation.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the durable provider checkpoint, or null before initialization.</returns>
    public Task<ProviderExecutionSnapshot?> ReadAsync(JobKey job, CancellationToken cancellationToken = default) =>
        database.WriteAsync((connection, transaction, ct) => Read(connection, transaction, job, ct, forUpdate: true), cancellationToken);

    /// <summary>Snapshots caller buffers, validates phase/counters and revision, and commits immutable payloads with a final lease fence.</summary>
    /// <param name="lease">Live fenced execution ownership for the request generation.</param>
    /// <param name="expectedRevision">Checkpoint revision required for a fenced write.</param>
    /// <param name="progress">New durable provider phase, counters and due time.</param>
    /// <param name="payloads">Immutable private checkpoint payloads to persist with the state transition.</param>
    /// <param name="releaseLease">Whether a successful checkpoint update relinquishes execution ownership.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the fenced write disposition and retained execution snapshot when available.</returns>
    public async Task<ProviderWriteResult> SaveAsync(ExecutionLease lease, long expectedRevision, ProviderProgress progress,
        IReadOnlyList<ProviderPayloadWrite> payloads, bool releaseLease = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(progress); ArgumentNullException.ThrowIfNull(payloads);
        cancellationToken.ThrowIfCancellationRequested();
        // Snapshot caller-owned buffers before hashing or crossing an asynchronous boundary.
        var writes = payloads.Select(p => new ProviderPayloadWrite(p.Kind, p.Content.ToArray())).ToArray();
        if (writes.Select(p => p.Kind).Distinct().Count() != writes.Length || writes.Any(p => !Enum.IsDefined(p.Kind)))
            throw new ArgumentException("Invalid checkpoint payload set.", nameof(payloads));
        return await Write(async (connection, transaction, ct) =>
        {
            if (await LockOwnedJob(connection, transaction, lease, ct) is null) return new(ProviderWriteDisposition.LeaseLost);
            var current = await Read(connection, transaction, lease.Job, ct);
            if (current is null || current.Revision != expectedRevision || !CanAdvance(current, progress)) return new(ProviderWriteDisposition.Conflict);
            var descriptors = current.Payloads.ToDictionary(p => p.Kind);
            long required = 0;
            foreach (var write in writes)
            {
                var hash = Convert.ToHexStringLower(SHA256.HashData(write.Content.Span));
                if (descriptors.TryGetValue(write.Kind, out var saved))
                {
                    if (saved.Sha256 != hash || saved.ByteLength != write.Content.Length) return new(ProviderWriteDisposition.Conflict);
                }
                else
                {
                    if (write.Content.Length > current.MaximumPayloadBytes) return new(ProviderWriteDisposition.CapacityUnavailable);
                    required = checked(required + write.Content.Length);
                    descriptors.Add(write.Kind, new(write.Kind, hash, write.Content.Length));
                }
            }
            if (required > current.ReservedBytes - current.UsedBytes) return new(ProviderWriteDisposition.CapacityUnavailable);
            if (progress.Phase == ProviderExecutionPhase.Prepared && !descriptors.ContainsKey(ProviderPayloadKind.PreparedEvidence) ||
                progress.Phase == ProviderExecutionPhase.ResultReady &&
                    (!descriptors.ContainsKey(ProviderPayloadKind.ResultText) || !descriptors.ContainsKey(ProviderPayloadKind.ResultEvidence)))
                return new(ProviderWriteDisposition.Conflict);
            foreach (var write in writes.Where(w => !current.Payloads.Any(p => p.Kind == w.Kind)))
            {
                await using var insert = PostgresDatabase.Command(connection, transaction, """
                    INSERT INTO ocr_service.provider_payloads(request_id,generation,kind,digest,byte_length,content)
                    VALUES (@id,@generation,@kind,@digest,@length,@content)
                    """, ("id", lease.Job.RequestId), ("generation", lease.Job.Generation), ("kind", PayloadName(write.Kind)),
                    ("digest", descriptors[write.Kind].Sha256), ("length", write.Content.Length), ("content", write.Content.ToArray()));
                await insert.ExecuteNonQueryAsync(ct);
            }
            await using (var update = PostgresDatabase.Command(connection, transaction, """
                UPDATE ocr_service.provider_executions SET phase=@phase,next_due_at=@due,progress_json=@progress,
                    requires_review=requires_review OR @review,revision=revision+1 WHERE request_id=@id AND generation=@generation
                """, ("phase", PhaseName(progress.Phase)), ("due", progress.NextDueAt.ToUniversalTime()), ("progress", Serialize(progress)),
                ("review", progress.Phase == ProviderExecutionPhase.SubmissionUnknown), ("id", lease.Job.RequestId), ("generation", lease.Job.Generation)))
                await update.ExecuteNonQueryAsync(ct);
            await CheckFence(connection, transaction, lease, ct);
            if (releaseLease)
            {
                await using var release = PostgresDatabase.Command(connection, transaction, """
                    UPDATE ocr_service.jobs SET state='pending',lease_token=NULL,lease_owner=NULL,lease_until=NULL,
                        revision=revision+1,updated_at=clock_timestamp() WHERE request_id=@id AND generation=@generation
                        AND state='leased' AND lease_token=@token AND lease_owner=@owner AND lease_until > clock_timestamp()
                    """, ("id", lease.Job.RequestId), ("generation", lease.Job.Generation), ("token", lease.Token), ("owner", lease.Owner));
                if (await release.ExecuteNonQueryAsync(ct) != 1) throw new LostLease();
            }
            return new(ProviderWriteDisposition.Applied, await Read(connection, transaction, lease.Job, ct));
        }, cancellationToken);
    }

    /// <summary>Reads one private payload with sequential access and verifies exact length and SHA-256 identity.</summary>
    /// <param name="job">Exact durable request identifier and attempt generation.</param>
    /// <param name="kind">Private checkpoint payload role to read or encode.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the exact bounded artifact, rendition or checkpoint bytes produced or verified by this boundary.</returns>
    public Task<byte[]> ReadPayloadAsync(JobKey job, ProviderPayloadKind kind, CancellationToken cancellationToken = default) =>
        database.ReadAsync(async (connection, ct) =>
        {
            await using var command = PostgresDatabase.Command(connection, null, """
                SELECT p.digest,p.byte_length,e.payload_limit_bytes,p.content FROM ocr_service.provider_payloads p
                JOIN ocr_service.provider_executions e USING(request_id,generation)
                WHERE p.request_id=@id AND p.generation=@generation AND p.kind=@kind
                """, ("id", job.RequestId), ("generation", job.Generation), ("kind", PayloadName(kind)));
            await using var reader = await command.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess, ct);
            if (!await reader.ReadAsync(ct)) throw new InvalidDataException("Checkpoint content is unavailable.");
            var digest = reader.GetString(0); var length = reader.GetInt32(1); var limit = reader.GetInt32(2);
            if (length < 0 || length > limit) throw new InvalidDataException("Checkpoint length mismatch.");
            var bytes = new byte[length];
            await using var content = reader.GetStream(3);
            await content.ReadExactlyAsync(bytes, ct);
            if (content.ReadByte() != -1 || Convert.ToHexStringLower(SHA256.HashData(bytes)) != digest)
                throw new InvalidDataException("Checkpoint integrity mismatch.");
            return bytes;
        }, cancellationToken);

    /// <summary>Returns due pending/expired cloud work, including admitted cloud jobs whose checkpoint initialization was interrupted.</summary>
    /// <param name="maximum">Maximum number of eligible request-generation identities returned in this batch.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding a bounded set of exact request/generation identities eligible for this scheduling or cleanup query.</returns>
    public Task<IReadOnlyList<JobKey>> ListDueAsync(int maximum, CancellationToken cancellationToken = default)
    {
        if (maximum < 1 || maximum > database.MaximumOutboxBatch) throw new ArgumentOutOfRangeException(nameof(maximum));
        return database.ReadAsync<IReadOnlyList<JobKey>>(async (connection, ct) =>
        {
            await using var command = PostgresDatabase.Command(connection, null, """
                SELECT j.request_id,j.generation FROM ocr_service.jobs j LEFT JOIN ocr_service.provider_executions e USING(request_id,generation)
                WHERE ((e.phase <> 'terminal' AND e.next_due_at <= clock_timestamp()) OR
                    (e.request_id IS NULL AND j.request_body::jsonb->>'schema_id' = 'urn:sd6:ocr:g5:v6'))
                    AND (j.state='pending' OR j.state='leased' AND j.lease_until <= clock_timestamp())
                ORDER BY COALESCE(e.next_due_at,j.created_at),j.request_id,j.generation LIMIT @maximum
                """, ("maximum", maximum));
            var values = new List<JobKey>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) values.Add(new(reader.GetGuid(0), reader.GetInt64(1)));
            return values;
        }, cancellationToken);
    }

    /// <summary>Finds retained non-review terminal checkpoints whose minimum retention elapsed.</summary>
    /// <param name="maximum">Maximum number of eligible request-generation identities returned in this batch.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding a bounded set of exact request/generation identities eligible for this scheduling or cleanup query.</returns>
    public Task<IReadOnlyList<JobKey>> ListCleanupCandidatesAsync(int maximum, CancellationToken cancellationToken = default)
    {
        if (maximum < 1 || maximum > database.MaximumOutboxBatch) throw new ArgumentOutOfRangeException(nameof(maximum));
        return database.ReadAsync<IReadOnlyList<JobKey>>(async (connection, ct) =>
        {
            await using var command = PostgresDatabase.Command(connection, null, """
                SELECT e.request_id,e.generation FROM ocr_service.provider_executions e JOIN ocr_service.jobs j USING(request_id,generation)
                CROSS JOIN ocr_service.checkpoint_capacity c WHERE c.singleton AND j.state='completed' AND NOT e.requires_review
                    AND e.reservation_bytes > 0 AND e.phase IN ('result_ready','failed')
                    AND j.updated_at + make_interval(secs => c.terminal_retention_seconds) <= clock_timestamp()
                ORDER BY j.updated_at,e.request_id,e.generation LIMIT @maximum
                """, ("maximum", maximum));
            var values = new List<JobKey>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) values.Add(new(reader.GetGuid(0), reader.GetInt64(1)));
            return values;
        }, cancellationToken);
    }

    /// <summary>Requires matching terminal job/outbox, positive artifact proof, retention and revision before authorizing private payload cleanup.</summary>
    /// <param name="job">Exact durable request identifier and attempt generation.</param>
    /// <param name="expectedRevision">Checkpoint revision required for a fenced write.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the fenced write disposition and retained execution snapshot when available.</returns>
    public async Task<ProviderWriteResult> MarkCleanupEligibleAsync(JobKey job, long expectedRevision, CancellationToken cancellationToken = default)
    {
        if (cleanupVerifier is null) return new(ProviderWriteDisposition.Conflict);
        var snapshot = await ReadAsync(job, cancellationToken);
        if (snapshot is null || snapshot.Revision != expectedRevision || snapshot.RequiresReview ||
            snapshot.Progress.Phase is not (ProviderExecutionPhase.ResultReady or ProviderExecutionPhase.Failed)) return new(ProviderWriteDisposition.Conflict);
        var completedBody = await database.ReadAsync(async (connection, ct) =>
        {
            await using var command = PostgresDatabase.Command(connection, null,
                """
                SELECT j.outcome_body FROM ocr_service.jobs j JOIN ocr_service.outbox o
                    ON o.event_id=j.outcome_event_id AND o.request_id=j.request_id AND o.generation=j.generation AND o.body=j.outcome_body
                WHERE j.request_id=@id AND j.generation=@generation AND j.state='completed'
                """,
                ("id", job.RequestId), ("generation", job.Generation));
            return await command.ExecuteScalarAsync(ct) as string;
        }, cancellationToken);
        if (completedBody is null || !await cleanupVerifier.VerifyAsync(job, completedBody, snapshot.Payloads, cancellationToken))
            return new(ProviderWriteDisposition.Conflict);
        _ = contracts.ReadOutcome(completedBody);
        using (var outcome = JsonDocument.Parse(completedBody))
            if (outcome.RootElement.GetProperty("event_type").GetString() !=
                (snapshot.Progress.Phase == ProviderExecutionPhase.ResultReady ? "OcrCompleted" : "OcrFailed"))
                return new(ProviderWriteDisposition.Conflict);
        return await database.WriteAsync(async (connection, transaction, ct) =>
        {
            if (!await IsCompleted(connection, transaction, job, ct)) return new ProviderWriteResult(ProviderWriteDisposition.Conflict);
            var current = await Read(connection, transaction, job, ct, forUpdate: true);
            if (current is null || current.Revision != expectedRevision || current.RequiresReview ||
                current.Progress.Phase is not (ProviderExecutionPhase.ResultReady or ProviderExecutionPhase.Failed))
                return new(ProviderWriteDisposition.Conflict);
            if (current.CleanupEligible) return new(ProviderWriteDisposition.Duplicate, current);
            await using (var retained = PostgresDatabase.Command(connection, transaction, """
                SELECT j.updated_at+make_interval(secs => c.terminal_retention_seconds) <= clock_timestamp()
                FROM ocr_service.jobs j CROSS JOIN ocr_service.checkpoint_capacity c
                WHERE c.singleton AND j.request_id=@id AND j.generation=@generation
                """, ("id", job.RequestId), ("generation", job.Generation)))
                if (await retained.ExecuteScalarAsync(ct) is not true) return new(ProviderWriteDisposition.Conflict);
            await using var mark = PostgresDatabase.Command(connection, transaction, """
                UPDATE ocr_service.provider_executions SET cleanup_eligible=true,revision=revision+1 WHERE request_id=@id AND generation=@generation
                """, ("id", job.RequestId), ("generation", job.Generation));
            await mark.ExecuteNonQueryAsync(ct);
            return new(ProviderWriteDisposition.Applied, await Read(connection, transaction, job, ct));
        }, cancellationToken);
    }

    /// <summary>Deletes only eligible non-review terminal payloads and releases their capacity while retaining execution identity.</summary>
    /// <param name="job">Exact durable request identifier and attempt generation.</param>
    /// <param name="expectedRevision">Checkpoint revision required for a fenced write.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the fenced write disposition and retained execution snapshot when available.</returns>
    public Task<ProviderWriteResult> CleanupAsync(JobKey job, long expectedRevision, CancellationToken cancellationToken = default) =>
        database.WriteAsync(async (connection, transaction, ct) =>
        {
            if (!await IsCompleted(connection, transaction, job, ct)) return new ProviderWriteResult(ProviderWriteDisposition.Conflict);
            var current = await Read(connection, transaction, job, ct, forUpdate: true);
            if (current is null || current.Revision != expectedRevision || !current.CleanupEligible || current.RequiresReview)
                return new(ProviderWriteDisposition.Conflict);
            if (current.ReservedBytes == 0) return new(ProviderWriteDisposition.Duplicate, current);
            await using (var remove = PostgresDatabase.Command(connection, transaction,
                "DELETE FROM ocr_service.provider_payloads WHERE request_id=@id AND generation=@generation",
                ("id", job.RequestId), ("generation", job.Generation))) await remove.ExecuteNonQueryAsync(ct);
            var terminal = current.Progress with { Phase = ProviderExecutionPhase.Terminal };
            await using var release = PostgresDatabase.Command(connection, transaction, """
                UPDATE ocr_service.provider_executions SET reservation_bytes=0,phase='terminal',progress_json=@progress,revision=revision+1
                    WHERE request_id=@id AND generation=@generation
                """, ("id", job.RequestId), ("generation", job.Generation), ("progress", Serialize(terminal)));
            await release.ExecuteNonQueryAsync(ct);
            return new(ProviderWriteDisposition.Applied, await Read(connection, transaction, job, ct));
        }, cancellationToken);

    /// <summary>Enforces phase transitions, monotonic budgets, retained operation identity and deadline/review constraints.</summary>
    /// <param name="current">Retained checkpoint whose immutable identity and monotonic counters must be preserved.</param>
    /// <param name="next">Proposed checkpoint progress to validate.</param>
    /// <returns>True only when the next checkpoint preserves identity, monotonic budgets and allowed transitions.</returns>
    private static bool CanAdvance(ProviderExecutionSnapshot current, ProviderProgress next)
    {
        var old = current.Progress; var limits = current.Limits;
        if (current.CleanupEligible || current.RequiresReview || next.NextDueAt > current.Deadline ||
            next.LastFailure is not null && !Enum.IsDefined(next.LastFailure.Value) ||
            next.SubmissionAttempts < old.SubmissionAttempts || next.SubmissionAttempts > limits.MaximumSubmissionAttempts ||
            next.StatusCalls < old.StatusCalls || next.StatusCalls > limits.MaximumStatusCalls ||
            next.ReadFailures < old.ReadFailures || next.ReadFailures > limits.MaximumReadFailures ||
            old.OperationId is not null && next.OperationId != old.OperationId || next.SubmissionId == Guid.Empty || next.OperationId == Guid.Empty)
            return false;
        if (next.Phase == ProviderExecutionPhase.SubmissionReserved && old.Phase != ProviderExecutionPhase.SubmissionReserved)
            return old.Phase is ProviderExecutionPhase.Prepared or ProviderExecutionPhase.Rejected && next.SubmissionId is not null &&
                next.SubmissionId != old.SubmissionId && next.SubmissionAttempts == old.SubmissionAttempts + 1 &&
                next.OperationId is null && next.RejectionStatus is null && next.StatusCalls == old.StatusCalls && next.ReadFailures == old.ReadFailures;
        if (next.SubmissionId != old.SubmissionId || next.SubmissionAttempts != old.SubmissionAttempts) return false;
        if (next.Phase == ProviderExecutionPhase.Failed) return old.Phase != ProviderExecutionPhase.SubmissionReserved;
        if (next.Phase == ProviderExecutionPhase.SubmissionUnknown) return old.Phase == ProviderExecutionPhase.SubmissionReserved;
        if (next.Phase == ProviderExecutionPhase.Rejected)
            return old.Phase == ProviderExecutionPhase.SubmissionReserved && next.RejectionStatus is 400 or 401 or 403 or 404 or 413 or 415 or 429;
        if (next.Phase == ProviderExecutionPhase.Submitted && old.Phase == ProviderExecutionPhase.SubmissionReserved)
            return next.OperationId is not null;
        if (next.OperationId != old.OperationId) return false;
        return old.Phase switch
        {
            ProviderExecutionPhase.Preparing => next.Phase is ProviderExecutionPhase.Preparing or ProviderExecutionPhase.Prepared or ProviderExecutionPhase.ResultReady,
            ProviderExecutionPhase.Prepared => next.Phase == ProviderExecutionPhase.Prepared,
            ProviderExecutionPhase.Submitted => next.Phase is ProviderExecutionPhase.Submitted or ProviderExecutionPhase.Retrieving,
            ProviderExecutionPhase.Retrieving => next.Phase is ProviderExecutionPhase.Retrieving or ProviderExecutionPhase.ResultReady,
            ProviderExecutionPhase.ResultReady => next.Phase == ProviderExecutionPhase.ResultReady,
            ProviderExecutionPhase.Rejected => next.Phase == ProviderExecutionPhase.Rejected,
            ProviderExecutionPhase.SubmissionReserved => next == old,
            _ => false
        };
    }

    /// <summary>Reconstructs immutable binding, persisted progress and payload descriptors from service-owned rows.</summary>
    /// <param name="connection">Open PostgreSQL connection owned by the enclosing operation.</param>
    /// <param name="transaction">Caller-owned transaction containing the related state changes.</param>
    /// <param name="job">Exact durable request identifier and attempt generation.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <param name="forUpdate">Whether to lock the selected durable row within the caller's transaction.</param>
    /// <returns>A task yielding the durable provider checkpoint, or null before initialization.</returns>
    private static async Task<ProviderExecutionSnapshot?> Read(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        JobKey job, CancellationToken ct, bool forUpdate = false)
    {
        ProviderExecutionSnapshot value;
        await using (var command = PostgresDatabase.Command(connection, transaction, """
            SELECT binding_json,limits_json,deadline_at,next_due_at,phase,revision,reservation_bytes,used_bytes,payload_limit_bytes,
                processing_holder,producer_holder,requires_review,cleanup_eligible,progress_json
            FROM ocr_service.provider_executions WHERE request_id=@id AND generation=@generation
            """ + (forUpdate ? " FOR UPDATE" : ""), ("id", job.RequestId), ("generation", job.Generation)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return null;
            var binding = JsonSerializer.Deserialize<ProviderExecutionBinding>(reader.GetString(0)) ?? throw new InvalidDataException("Invalid provider binding.");
            var limits = JsonSerializer.Deserialize<ProviderExecutionLimits>(reader.GetString(1)) ?? throw new InvalidDataException("Invalid execution limits.");
            var counters = JsonSerializer.Deserialize<ProgressState>(reader.GetString(13)) ?? throw new InvalidDataException("Invalid progress state.");
            var progress = new ProviderProgress(ParsePhase(reader.GetString(4)), reader.GetFieldValue<DateTimeOffset>(3), counters.SubmissionId,
                counters.OperationId, counters.SubmissionAttempts, counters.StatusCalls, counters.ReadFailures, counters.RejectionStatus, counters.LastFailure);
            ValidateBinding(binding, limits);
            value = new(job, binding, limits, reader.GetFieldValue<DateTimeOffset>(2), progress, reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7),
                reader.GetInt32(8), reader.GetString(9), reader.GetString(10), reader.GetBoolean(11), reader.GetBoolean(12), []);
        }
        await using var payloads = PostgresDatabase.Command(connection, transaction, """
            SELECT kind,digest,byte_length FROM ocr_service.provider_payloads WHERE request_id=@id AND generation=@generation ORDER BY kind
            """, ("id", job.RequestId), ("generation", job.Generation));
        var descriptors = new List<ProviderPayloadDescriptor>();
        await using var descriptorReader = await payloads.ExecuteReaderAsync(ct);
        while (await descriptorReader.ReadAsync(ct)) descriptors.Add(new(ParsePayload(descriptorReader.GetString(0)), descriptorReader.GetString(1), descriptorReader.GetInt32(2)));
        return value with { Payloads = descriptors.AsReadOnly() };
    }

    /// <summary>Uses one transaction and maps internal capacity/lease rollback signals to explicit write dispositions.</summary>
    /// <param name="action">Fenced provider-checkpoint mutation executed inside one owned transaction.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the fenced write disposition and retained execution snapshot when available.</returns>
    private async Task<ProviderWriteResult> Write(Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task<ProviderWriteResult>> action, CancellationToken ct)
    {
        try
        {
            return await database.WriteAsync(async (connection, transaction, token) =>
            {
                try { return await action(connection, transaction, token); }
                catch (PostgresException error) when (error.SqlState == "P5401") { throw new CapacityUnavailable(); }
            }, ct);
        }
        catch (LostLease) { return new(ProviderWriteDisposition.LeaseLost); }
        catch (CapacityUnavailable) { return new(ProviderWriteDisposition.CapacityUnavailable); }
    }
    /// <summary>Internal rollback signal when the job fence expires during a checkpoint update.</summary>
    private sealed class LostLease : Exception;
    /// <summary>Internal rollback signal for the database checkpoint-capacity guard.</summary>
    private sealed class CapacityUnavailable : Exception;
    /// <summary>Locked live-job request identity and database timestamps used to initialize or fence checkpoints.</summary>
    /// <param name="Body">Immutable retained request or event body.</param>
    /// <param name="Fingerprint">Digest of canonical envelope content.</param>
    /// <param name="Created">Durable admission timestamp from the database.</param>
    /// <param name="Now">Current database time used for checkpoint initialization.</param>
    private sealed record OwnedJob(string Body, string Fingerprint, DateTimeOffset Created, DateTimeOffset Now);
    /// <summary>Locks only a matching unexpired token/owner job and returns its retained request evidence.</summary>
    /// <param name="connection">Open PostgreSQL connection owned by the enclosing operation.</param>
    /// <param name="transaction">Caller-owned transaction containing the related state changes.</param>
    /// <param name="lease">Live fenced execution ownership for the request generation.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the locked matching live job evidence, or null when ownership is unavailable.</returns>
    private static async Task<OwnedJob?> LockOwnedJob(NpgsqlConnection connection, NpgsqlTransaction transaction, ExecutionLease lease, CancellationToken ct)
    {
        await using var command = PostgresDatabase.Command(connection, transaction, """
            SELECT request_body,fingerprint,created_at,clock_timestamp() FROM ocr_service.jobs
            WHERE request_id=@id AND generation=@generation AND state='leased' AND lease_token=@token
                AND lease_owner=@owner AND lease_until > clock_timestamp() FOR UPDATE
            """, ("id", lease.Job.RequestId), ("generation", lease.Job.Generation), ("token", lease.Token), ("owner", lease.Owner));
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(reader.GetString(0), reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2), reader.GetFieldValue<DateTimeOffset>(3)) : null;
    }
    /// <summary>Rechecks live job ownership before committing checkpoint effects.</summary>
    /// <param name="connection">Open PostgreSQL connection owned by the enclosing operation.</param>
    /// <param name="transaction">Caller-owned transaction containing the related state changes.</param>
    /// <param name="lease">Live fenced execution ownership for the request generation.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    private static async Task CheckFence(NpgsqlConnection connection, NpgsqlTransaction transaction, ExecutionLease lease, CancellationToken ct)
    {
        if (await LockOwnedJob(connection, transaction, lease, ct) is null) throw new LostLease();
    }
    /// <summary>Locks the job row and requires terminal shared processing state.</summary>
    /// <param name="connection">Open PostgreSQL connection owned by the enclosing operation.</param>
    /// <param name="transaction">Caller-owned transaction containing the related state changes.</param>
    /// <param name="job">Exact durable request identifier and attempt generation.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding true only when the locked shared job is terminal.</returns>
    private static async Task<bool> IsCompleted(NpgsqlConnection connection, NpgsqlTransaction transaction, JobKey job, CancellationToken ct)
    {
        await using var command = PostgresDatabase.Command(connection, transaction,
            "SELECT state='completed' FROM ocr_service.jobs WHERE request_id=@id AND generation=@generation FOR UPDATE",
            ("id", job.RequestId), ("generation", job.Generation));
        return await command.ExecuteScalarAsync(ct) is true;
    }
    /// <summary>Requires the supported cloud provider, model/API/resource identity and positive retry budgets.</summary>
    /// <param name="binding">Immutable provider, resource, model and API identity.</param>
    /// <param name="limits">Retained maximum submission attempts, status calls and read failures.</param>
    private static void ValidateBinding(ProviderExecutionBinding binding, ProviderExecutionLimits limits)
    {
        ArgumentNullException.ThrowIfNull(binding); ArgumentNullException.ThrowIfNull(limits);
        if (binding.Policy.ProviderId != OcrProviderPolicy.AzureDocumentIntelligence || binding.ResourceAlias is not { Length: >= 1 and <= 128 } ||
            !binding.ResourceAlias.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') || binding.ModelId != "prebuilt-read" ||
            binding.ApiVersion != "2024-11-30" || limits.MaximumSubmissionAttempts < 1 || limits.MaximumStatusCalls < 1 || limits.MaximumReadFailures < 1)
            throw new ArgumentException("Invalid cloud execution binding or retry budget.");
    }
    /// <summary>Serialized checkpoint counters and remote identities stored beside indexed phase/due columns.</summary>
    /// <param name="SubmissionId">Identity of the fenced remote submission reservation.</param>
    /// <param name="OperationId">Accepted Azure operation identifier, or null before positively known.</param>
    /// <param name="SubmissionAttempts">Submission attempts already reserved.</param>
    /// <param name="StatusCalls">Status/result-read calls already reserved.</param>
    /// <param name="ReadFailures">Retryable read failures already consumed.</param>
    /// <param name="RejectionStatus">Definite remote rejection status, if retained.</param>
    /// <param name="LastFailure">Last persisted safe provider failure category.</param>
    private sealed record ProgressState(Guid? SubmissionId, Guid? OperationId, int SubmissionAttempts, int StatusCalls, int ReadFailures, int? RejectionStatus, ProviderExecutionFailure? LastFailure);
    /// <summary>Serializes only the persisted progress counters and remote identities.</summary>
    /// <param name="value">Current provider phase, due time, counters and remote identities.</param>
    /// <returns>The retained progress-counter and remote-identity JSON representation.</returns>
    private static string Serialize(ProviderProgress value) => JsonSerializer.Serialize(new ProgressState(value.SubmissionId, value.OperationId,
        value.SubmissionAttempts, value.StatusCalls, value.ReadFailures, value.RejectionStatus, value.LastFailure));
    /// <summary>Maps provider phases to their stable database spellings.</summary>
    /// <param name="phase">Provider phase to map to its stable stored name.</param>
    /// <returns>The stable database spelling of the provider phase.</returns>
    private static string PhaseName(ProviderExecutionPhase phase) => phase switch
    {
        ProviderExecutionPhase.SubmissionReserved => "submission_reserved", ProviderExecutionPhase.ResultReady => "result_ready",
        ProviderExecutionPhase.SubmissionUnknown => "submission_unknown", _ when Enum.IsDefined(phase) => phase.ToString().ToLowerInvariant(),
        _ => throw new ArgumentOutOfRangeException(nameof(phase))
    };
    /// <summary>Requires an exact supported stored provider phase name.</summary>
    /// <param name="value">Retained provider-phase database spelling.</param>
    /// <returns>The supported provider phase matching its stored name.</returns>
    private static ProviderExecutionPhase ParsePhase(string value) => Enum.GetValues<ProviderExecutionPhase>().Single(p => PhaseName(p) == value);
    /// <summary>Maps private payload roles to their stable database spellings.</summary>
    /// <param name="kind">Private checkpoint payload role to read or encode.</param>
    /// <returns>The stable database spelling of the private payload role.</returns>
    private static string PayloadName(ProviderPayloadKind kind) => kind switch
    {
        ProviderPayloadKind.PreparedInput => "prepared_input", ProviderPayloadKind.PreparedEvidence => "prepared_evidence",
        ProviderPayloadKind.ResultText => "result_text", ProviderPayloadKind.ResultEvidence => "result_evidence", ProviderPayloadKind.ResultPdf => "result_pdf",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
    /// <summary>Requires an exact supported stored payload role.</summary>
    /// <param name="value">Retained private checkpoint payload-role spelling.</param>
    /// <returns>The supported private payload role matching its stored name.</returns>
    private static ProviderPayloadKind ParsePayload(string value) => Enum.GetValues<ProviderPayloadKind>().Single(p => PayloadName(p) == value);
}
