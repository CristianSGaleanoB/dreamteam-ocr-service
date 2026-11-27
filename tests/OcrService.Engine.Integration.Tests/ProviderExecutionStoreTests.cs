using OcrEventContracts = PaperlessAcl.Contracts.G5Contracts;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using OcrService.Application.Configuration;
using OcrService.Application.Jobs;
using OcrService.Application.Providers;
using OcrService.Infrastructure.Contracts;
using OcrService.Infrastructure.Persistence;
using OcrService.Infrastructure.Engines.AzureDocumentIntelligence;
using PaperlessAcl.Contracts;

namespace OcrService.Engine.Integration.Tests;

/// <summary>Opt-in native tests; only a positively identified, separately owned synthetic server is accepted.</summary>
[Trait("Category", "ProviderPersistence")]
public sealed class ProviderExecutionStoreTests : IAsyncLifetime
{
    private string adminConnection = "";
    private DatabaseOptions runtime = null!;
    private DatabaseOptions migrator = null!;
    private OcrJobEventContracts contracts = null!;
    private JsonObject vector = null!;
    private PostgresJobStore jobs = null!;
    private PostgresProviderExecutionStore store = null!;
    private static readonly CheckpointStorageOptions Storage = new()
    { MaximumRetainedBytes = 6000, MaximumBytesPerExecution = 4000, MaximumPayloadBytes = 2000, TerminalRetentionSeconds = 1 };
    private static readonly ProviderExecutionBinding Binding = new(
        new(OcrProviderPolicy.AzureDocumentIntelligence, 1, new('e', 64), new('d', 64)), "synthetic-resource", "prebuilt-read", "2024-11-30");
    private static readonly ProviderExecutionLimits Limits = new(2, 6, 3);

    public async Task InitializeAsync()
    {
        var fixturePath = Environment.GetEnvironmentVariable("OCR_PROVIDER_TEST_FIXTURE")
            ?? throw new InvalidOperationException("Native checkpoint tests require an explicit owned-server fixture.");
        using var fixture = JsonDocument.Parse(await File.ReadAllTextAsync(fixturePath));
        var socket = fixture.RootElement.GetProperty("socket_directory").GetString()!;
        if (!Path.IsPathFullyQualified(socket) || !Directory.Exists(socket)) throw new InvalidOperationException("Invalid owned-server socket.");
        var builder = new NpgsqlConnectionStringBuilder
        { Host = socket, Database = "postgres", Username = "postgres", SslMode = SslMode.Disable, Pooling = false, Timeout = 5 };
        await using var admin = new NpgsqlConnection(builder.ConnectionString);
        await admin.OpenAsync();
        await using (var marker = new NpgsqlCommand("SELECT value FROM adi_test_fixture.identity", admin))
            Assert.Equal(fixture.RootElement.GetProperty("identity").GetGuid(), (Guid)(await marker.ExecuteScalarAsync())!);
        var suffix = Guid.NewGuid().ToString("N");
        var name = "adi_provider_" + suffix; var role = "adi_worker_" + suffix;
        await using (var create = new NpgsqlCommand($"CREATE ROLE {role} LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS", admin))
            await create.ExecuteNonQueryAsync();
        await using (var create = new NpgsqlCommand($"CREATE DATABASE {name}", admin)) await create.ExecuteNonQueryAsync();
        builder.Database = name; adminConnection = builder.ConnectionString;
        migrator = Options(adminConnection, role);
        await PostgresMigrations.ApplyProviderExecutionAsync(migrator, Storage);
        builder.Username = role; runtime = Options(builder.ConnectionString, role);
        var catalog = CanonicalCatalog.Verify(FindContracts());
        contracts = new(OcrEventContracts.ForCloud(catalog, [new(new(Binding.Policy.ProviderId, 1, Binding.Policy.ManifestDigest), Binding.Policy.EngineManifestDigest)]));
        vector = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(catalog, "vectors", "g5.v6.json")))!.AsObject();
        jobs = new(new PostgresDatabase(runtime), contracts);
        store = new(new PostgresDatabase(runtime), contracts, new SyntheticCleanupVerifier());
    }

    public Task DisposeAsync() => Task.CompletedTask; // Evidence databases belong only to the disposable test server.

    [Fact]
    public async Task MigrationIsIdempotentAndRuntimeCannotMigrateOrChangeCapacity()
    {
        await PostgresMigrations.ApplyProviderExecutionAsync(migrator, Storage);
        await Assert.ThrowsAsync<ArgumentException>(() => PostgresMigrations.ApplyProviderExecutionAsync(runtime, Storage));
        await using var connection = new NpgsqlConnection(runtime.ConnectionString); await connection.OpenAsync();
        await using var command = new NpgsqlCommand("UPDATE ocr_service.checkpoint_capacity SET maximum_bytes=999999", connection);
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync())).SqlState);
    }

    [Fact]
    public async Task AdmissionAndBeginAreIdempotentButAcceptedBindingCannotChange()
    {
        var (lease, request, _) = await Admit();
        Assert.Equal(AdmissionDisposition.Duplicate, (await jobs.AdmitAsync(request)).Disposition);
        var first = await Begin(lease);
        Assert.Equal(ProviderWriteDisposition.Applied, first.Disposition);
        var again = await Begin(lease);
        Assert.Equal(ProviderWriteDisposition.Duplicate, again.Disposition);
        Assert.Equal(first.Execution!.Binding, again.Execution!.Binding);
        Assert.Equal(first.Execution.Progress, again.Execution.Progress);
        Assert.Equal(first.Execution.Revision, again.Execution.Revision);
        Assert.Equal(first.Execution.ReservedBytes, again.Execution.ReservedBytes);
        Assert.Equal(ProviderWriteDisposition.Conflict, (await store.BeginAsync(lease, Binding with { ResourceAlias = "different" }, Limits, 3000)).Disposition);
        Assert.Equal(Binding, (await store.ReadAsync(lease.Job))!.Binding);
    }

    [Fact]
    public async Task JobProviderProjectionSurvivesDuplicateAdmissionAndRecoveryWithoutExecutionRecord()
    {
        var (lease, request, _) = await Admit();
        var sql = $"SELECT provider FROM ocr_service.job_providers WHERE request_id='{lease.Job.RequestId}'";
        Assert.Equal(OcrProviderPolicy.AzureDocumentIntelligence, await Scalar(sql));
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM ocr_service.provider_executions"));
        Assert.Equal(AdmissionDisposition.Duplicate, (await jobs.AdmitAsync(request)).Disposition);
        var saved = (await Begin(lease)).Execution!;
        await store.SaveAsync(lease, saved.Revision, saved.Progress, [], releaseLease: true);
        Assert.NotNull(await new PostgresJobStore(new PostgresDatabase(runtime), contracts).TryAcquireAsync(lease.Job, "recovered"));
        Assert.Equal(OcrProviderPolicy.AzureDocumentIntelligence, await Scalar(sql));
        Assert.Equal(request, (await jobs.ReadAsync(lease.Job))!.RequestBody);
    }

    [Fact]
    public async Task ProjectionUpgradePreservesHistoricalRecordsAndLeavesAmbiguousProvidersNull()
    {
        var (_, request, _) = await Admit();
        await using var connection = new NpgsqlConnection(adminConnection);
        await connection.OpenAsync();
        await using (var oldSchema = new NpgsqlCommand("DROP VIEW ocr_service.job_providers; DELETE FROM ocr_service.schema_migrations WHERE version=4", connection))
            await oldSchema.ExecuteNonQueryAsync();
        var local = JsonNode.Parse(File.ReadAllText(Path.Combine(FindContracts(), "catalog/vectors/g5.v5.json")))!["request"]!.ToJsonString();
        var bodies = new[] { local, "{}", "not-json", "{\"schema_id\":\"urn:sd6:ocr:g5:v5\"}", "{\"event_type\":\"DocumentReceived\",\"schema_id\":\"future\"}" };
        var ids = new List<Guid>();
        foreach (var body in bodies)
        {
            var id = Guid.NewGuid(); ids.Add(id);
            await using var insert = new NpgsqlCommand("INSERT INTO ocr_service.jobs(request_id,generation,request_body,fingerprint) VALUES (@id,1,@body,@fingerprint)", connection);
            insert.Parameters.AddWithValue("id", id); insert.Parameters.AddWithValue("body", body);
            insert.Parameters.AddWithValue("fingerprint", new string('a', 64));
            await insert.ExecuteNonQueryAsync();
        }
        await PostgresMigrations.ApplyProviderExecutionAsync(migrator, Storage);
        await PostgresMigrations.ApplyProviderExecutionAsync(migrator, Storage);
        Assert.Equal(4L, await Scalar("SELECT count(*) FROM ocr_service.schema_migrations WHERE version BETWEEN 1 AND 4"));
        Assert.Equal(OcrProviderPolicy.Local, await Scalar($"SELECT provider FROM ocr_service.job_providers WHERE request_id='{ids[0]}'"));
        foreach (var id in ids.Skip(1))
            Assert.Equal(DBNull.Value, await Scalar($"SELECT provider FROM ocr_service.job_providers WHERE request_id='{id}'"));
        Assert.Equal((long)bodies.Length - 1, await Scalar("SELECT count(*) FROM ocr_service.job_providers WHERE provider IS NULL"));
        Assert.Equal(AdmissionDisposition.Duplicate, (await jobs.AdmitAsync(request)).Disposition);
        await using var mutate = new NpgsqlCommand($"UPDATE ocr_service.jobs SET request_body='{{}}' WHERE request_id='{ids[0]}'", connection);
        Assert.Equal(PostgresErrorCodes.CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() => mutate.ExecuteNonQueryAsync())).SqlState);
    }

    [Fact]
    public async Task ProjectionGrantsAreReadOnlyAndAppliedDigestCannotChangeSilently()
    {
        await using var connection = new NpgsqlConnection(runtime.ConnectionString); await connection.OpenAsync();
        await using var grants = new NpgsqlCommand("""
            SELECT has_table_privilege(current_user,'ocr_service.job_providers','SELECT')
                AND NOT has_table_privilege(current_user,'ocr_service.job_providers','INSERT')
                AND NOT has_table_privilege(current_user,'ocr_service.job_providers','UPDATE')
                AND NOT has_table_privilege(current_user,'ocr_service.job_providers','DELETE')
            """, connection);
        Assert.Equal(true, await grants.ExecuteScalarAsync());
        await using var admin = new NpgsqlConnection(adminConnection); await admin.OpenAsync();
        await using var tamper = new NpgsqlCommand("UPDATE ocr_service.schema_migrations SET digest='changed' WHERE version=4", admin);
        await tamper.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => PostgresMigrations.ApplyProviderExecutionAsync(migrator, Storage));
    }

    [Fact]
    public async Task AggregateReservationIsAtomicAcrossCompetingJobs()
    {
        var a = await Admit(); var b = await Admit();
        var results = await Task.WhenAll(store.BeginAsync(a.Lease, Binding, Limits, 4000), store.BeginAsync(b.Lease, Binding, Limits, 4000));
        Assert.Single(results, r => r.Disposition == ProviderWriteDisposition.Applied);
        Assert.Single(results, r => r.Disposition == ProviderWriteDisposition.CapacityUnavailable);
        Assert.Equal(4000L, Convert.ToInt64(await Scalar("SELECT reserved_bytes FROM ocr_service.checkpoint_capacity")));
        Assert.Equal(1L, Convert.ToInt64(await Scalar("SELECT count(*) FROM ocr_service.provider_executions")));
    }

    [Fact]
    public async Task CheckpointIsImmutableHashCheckedAndSurvivesARecreatedStore()
    {
        var (lease, _, _) = await Admit(); var start = (await Begin(lease)).Execution!;
        var bytes = new byte[] { 1, 2, 3, 4 };
        var prepared = await store.SaveAsync(lease, start.Revision, start.Progress with { Phase = ProviderExecutionPhase.Prepared },
            [new(ProviderPayloadKind.PreparedInput, bytes), new(ProviderPayloadKind.PreparedEvidence, "{}"u8.ToArray())]);
        Assert.Equal(ProviderWriteDisposition.Applied, prepared.Disposition);
        bytes[0] = 99;
        var recovered = new PostgresProviderExecutionStore(new PostgresDatabase(runtime), contracts);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, await recovered.ReadPayloadAsync(lease.Job, ProviderPayloadKind.PreparedInput));
        Assert.Equal(6L, (await recovered.ReadAsync(lease.Job))!.UsedBytes);
        Assert.Equal(ProviderWriteDisposition.Conflict, (await recovered.SaveAsync(lease, prepared.Execution!.Revision, prepared.Execution.Progress,
            [new(ProviderPayloadKind.PreparedInput, new byte[] { 8 })])).Disposition);
        Assert.Equal(6L, (await recovered.ReadAsync(lease.Job))!.UsedBytes);
    }

    [Fact]
    public async Task DeferralSchedulesByDatabaseTimeAndFencesTheOldOwner()
    {
        var (lease, _, _) = await Admit(); var start = (await Begin(lease)).Execution!;
        var future = start.Deadline;
        var deferred = await store.SaveAsync(lease, start.Revision, start.Progress with { NextDueAt = future }, [], releaseLease: true);
        Assert.Equal(ProviderWriteDisposition.Applied, deferred.Disposition);
        Assert.DoesNotContain(lease.Job, await store.ListDueAsync(10));
        Assert.Equal(JobState.Pending, (await jobs.ReadAsync(lease.Job))!.State);
        Assert.Equal(ProviderWriteDisposition.LeaseLost, (await store.SaveAsync(lease, deferred.Execution!.Revision, deferred.Execution.Progress, [])).Disposition);
        var next = (await jobs.TryAcquireAsync(lease.Job, "new-worker"))!;
        Assert.Equal(ProviderWriteDisposition.Applied, (await store.SaveAsync(next, deferred.Execution!.Revision,
            deferred.Execution.Progress with { NextDueAt = DateTimeOffset.UtcNow.AddSeconds(-1) }, [], releaseLease: true)).Disposition);
        Assert.Contains(lease.Job, await store.ListDueAsync(10));
    }

    [Fact]
    public async Task UnknownSubmissionCannotBeReservedAgainOrAutomaticallyCleaned()
    {
        var (lease, _, _) = await Admit(); var prepared = await Prepared(lease);
        var reserved = (await store.SaveAsync(lease, prepared.Revision, prepared.Progress with
        { Phase = ProviderExecutionPhase.SubmissionReserved, SubmissionId = Guid.NewGuid(), SubmissionAttempts = 1 }, [])).Execution!;
        var unknown = (await store.SaveAsync(lease, reserved.Revision, reserved.Progress with
        { Phase = ProviderExecutionPhase.SubmissionUnknown }, [], releaseLease: true)).Execution!;
        Assert.True(unknown.RequiresReview);
        var next = (await jobs.TryAcquireAsync(lease.Job, "recovery"))!;
        Assert.Equal(ProviderWriteDisposition.Conflict, (await store.SaveAsync(next, unknown.Revision,
            unknown.Progress with { Phase = ProviderExecutionPhase.SubmissionReserved, SubmissionId = Guid.NewGuid(), SubmissionAttempts = 2 }, [])).Disposition);
        Assert.Equal(ProviderWriteDisposition.Conflict, (await store.MarkCleanupEligibleAsync(lease.Job, unknown.Revision)).Disposition);
        Assert.NotEmpty(await store.ReadPayloadAsync(lease.Job, ProviderPayloadKind.PreparedEvidence));
    }

    [Fact]
    public async Task OversizedWritesRollbackAndDoNotConsumeReservation()
    {
        var (lease, _, _) = await Admit(); var start = (await Begin(lease)).Execution!;
        var failed = await store.SaveAsync(lease, start.Revision, start.Progress with { Phase = ProviderExecutionPhase.Prepared },
            [new(ProviderPayloadKind.PreparedEvidence, "{}"u8.ToArray()), new(ProviderPayloadKind.PreparedInput, new byte[2001])]);
        Assert.Equal(ProviderWriteDisposition.CapacityUnavailable, failed.Disposition);
        var stored = (await store.ReadAsync(lease.Job))!;
        Assert.Equal(start.Revision, stored.Revision); Assert.Equal(0L, stored.UsedBytes); Assert.Empty(stored.Payloads);
    }

    [Fact]
    public async Task CleanupReleasesCapacityOnlyAfterDurableCompletionAndKeepsIdentityLedger()
    {
        var (lease, _, completed) = await Admit(); var prepared = await Prepared(lease);
        Assert.Equal(ProviderWriteDisposition.Conflict, (await store.MarkCleanupEligibleAsync(lease.Job, prepared.Revision)).Disposition);
        var failed = (await store.SaveAsync(lease, prepared.Revision, prepared.Progress with { Phase = ProviderExecutionPhase.Failed }, [])).Execution!;
        var failure = JsonNode.Parse(completed)!;
        failure["event_type"] = "OcrFailed";
        failure["payload"] = JsonSerializer.SerializeToNode(new
            { disposition = "processing_failed", category = "deadline_exceeded", safe_code = "OCR_DEADLINE_EXCEEDED", retryable = false });
        completed = failure.ToJsonString();
        Assert.Equal(CompletionDisposition.Completed, await jobs.CompleteAsync(lease, completed));
        Assert.DoesNotContain(lease.Job, await store.ListCleanupCandidatesAsync(10));
        Assert.Equal(ProviderWriteDisposition.Conflict, (await store.MarkCleanupEligibleAsync(lease.Job, failed.Revision)).Disposition);
        await Task.Delay(TimeSpan.FromSeconds(Storage.TerminalRetentionSeconds + 0.1));
        Assert.Contains(lease.Job, await store.ListCleanupCandidatesAsync(10));
        var noProof = new PostgresProviderExecutionStore(new PostgresDatabase(runtime), contracts);
        Assert.Equal(ProviderWriteDisposition.Conflict, (await noProof.MarkCleanupEligibleAsync(lease.Job, failed.Revision)).Disposition);
        var eligible = (await store.MarkCleanupEligibleAsync(lease.Job, failed.Revision)).Execution!;
        Assert.True(eligible.CleanupEligible);
        var clean = (await store.CleanupAsync(lease.Job, eligible.Revision)).Execution!;
        Assert.Equal(0L, clean.UsedBytes); Assert.Equal(0L, clean.ReservedBytes); Assert.Empty(clean.Payloads);
        Assert.Equal(Binding, clean.Binding); Assert.Equal(ProviderExecutionPhase.Terminal, clean.Progress.Phase);
        Assert.Equal(0L, Convert.ToInt64(await Scalar("SELECT reserved_bytes FROM ocr_service.checkpoint_capacity")));
        Assert.Equal(1L, Convert.ToInt64(await Scalar("SELECT count(*) FROM ocr_service.outbox")));
        Assert.Equal(ProviderWriteDisposition.Duplicate, (await store.CleanupAsync(lease.Job, clean.Revision)).Disposition);
        Assert.Equal(CompletionDisposition.Duplicate, await jobs.CompleteAsync(lease, completed));
    }

    [Fact]
    public async Task CountersDeadlinesAndOperationIdsCannotBeResetOnRestart()
    {
        var (lease, _, _) = await Admit(); var prepared = await Prepared(lease);
        var reserved = (await store.SaveAsync(lease, prepared.Revision, prepared.Progress with
        { Phase = ProviderExecutionPhase.SubmissionReserved, SubmissionId = Guid.NewGuid(), SubmissionAttempts = 1 }, [])).Execution!;
        var submitted = (await store.SaveAsync(lease, reserved.Revision, reserved.Progress with
        { Phase = ProviderExecutionPhase.Submitted, OperationId = Guid.NewGuid() }, [])).Execution!;
        Assert.Equal(ProviderWriteDisposition.Conflict, (await store.SaveAsync(lease, submitted.Revision,
            submitted.Progress with { OperationId = Guid.NewGuid() }, [])).Disposition);
        Assert.Equal(ProviderWriteDisposition.Conflict, (await store.SaveAsync(lease, submitted.Revision,
            submitted.Progress with { SubmissionAttempts = 0 }, [])).Disposition);
        Assert.Equal(ProviderWriteDisposition.Conflict, (await store.SaveAsync(lease, submitted.Revision,
            submitted.Progress with { NextDueAt = submitted.Deadline.AddSeconds(1) }, [])).Disposition);
        Assert.Equal(ProviderWriteDisposition.Conflict, (await store.SaveAsync(lease, submitted.Revision,
            submitted.Progress with { StatusCalls = Limits.MaximumStatusCalls + 1 }, [])).Disposition);
    }

    [Fact]
    public async Task LeaseExpiryAndRevisionConflictsDoNotChangeCheckpointOrStableHolds()
    {
        var (lease, _, _) = await Admit(); var start = (await Begin(lease)).Execution!;
        Assert.Equal(ProviderWriteDisposition.Conflict, (await store.SaveAsync(lease, start.Revision + 1, start.Progress, [])).Disposition);
        await using (var connection = new NpgsqlConnection(adminConnection))
        {
            await connection.OpenAsync();
            await using var expire = new NpgsqlCommand("UPDATE ocr_service.jobs SET lease_until=clock_timestamp()-interval '1 second' WHERE request_id=@id", connection);
            expire.Parameters.AddWithValue("id", lease.Job.RequestId); await expire.ExecuteNonQueryAsync();
        }
        Assert.Equal(ProviderWriteDisposition.LeaseLost, (await store.SaveAsync(lease, start.Revision, start.Progress, [])).Disposition);
        Assert.Contains(lease.Job, await store.ListDueAsync(10));
        var next = (await jobs.TryAcquireAsync(lease.Job, "restarted-worker"))!;
        var continued = (await store.SaveAsync(next, start.Revision, start.Progress, [])).Execution!;
        Assert.Equal(start.Deadline, continued.Deadline); Assert.Equal(start.Binding, continued.Binding);
        Assert.Equal(start.ProcessingHolder, continued.ProcessingHolder); Assert.Equal(start.ProducerHolder, continued.ProducerHolder);
        Assert.Equal(ProviderWriteDisposition.LeaseLost, (await store.SaveAsync(lease, continued.Revision, continued.Progress, [])).Disposition);
    }

    [Fact]
    public async Task PerExecutionReservationAndPayloadIdempotencyRemainIndependentOfGlobalCapacity()
    {
        var (lease, _, _) = await Admit(); var start = (await store.BeginAsync(lease, Binding, Limits, 2500)).Execution!;
        var tooLarge = await store.SaveAsync(lease, start.Revision, start.Progress with { Phase = ProviderExecutionPhase.Prepared },
            [new(ProviderPayloadKind.PreparedInput, new byte[2000]), new(ProviderPayloadKind.PreparedEvidence, new byte[501])]);
        Assert.Equal(ProviderWriteDisposition.CapacityUnavailable, tooLarge.Disposition);
        Assert.Equal(0L, (await store.ReadAsync(lease.Job))!.UsedBytes);
        var saved = (await store.SaveAsync(lease, start.Revision, start.Progress with { Phase = ProviderExecutionPhase.Prepared },
            [new(ProviderPayloadKind.PreparedEvidence, "{}"u8.ToArray())])).Execution!;
        var duplicate = (await store.SaveAsync(lease, saved.Revision, saved.Progress,
            [new(ProviderPayloadKind.PreparedEvidence, "{}"u8.ToArray())])).Execution!;
        Assert.Equal(2L, duplicate.UsedBytes); Assert.Single(duplicate.Payloads);
    }

    [Fact]
    public async Task StoredContentCorruptionIsRejectedBeforeUse()
    {
        var (lease, _, _) = await Admit(); _ = await Prepared(lease);
        // Deliberately simulate storage corruption as the test administrator. Runtime cannot bypass immutable-content triggers.
        await using var connection = new NpgsqlConnection(adminConnection); await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var corrupt = new NpgsqlCommand("SET LOCAL session_replication_role=replica; UPDATE ocr_service.provider_payloads SET digest=@digest WHERE request_id=@id", connection, transaction);
        corrupt.Parameters.AddWithValue("digest", new string('0', 64)); corrupt.Parameters.AddWithValue("id", lease.Job.RequestId);
        await corrupt.ExecuteNonQueryAsync(); await transaction.CommitAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadPayloadAsync(lease.Job, ProviderPayloadKind.PreparedEvidence));
    }

    [Fact]
    public async Task MigrationRejectsSilentCapacityPolicyChanges()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => PostgresMigrations.ApplyProviderExecutionAsync(migrator,
            Storage with { MaximumRetainedBytes = Storage.MaximumRetainedBytes + 1 }));
        Assert.Equal(Storage.MaximumRetainedBytes, Convert.ToInt64(await Scalar("SELECT maximum_bytes FROM ocr_service.checkpoint_capacity")));
    }

    [Fact]
    public async Task FencedCoordinatorResumesRealStoredOperationAndCheckpointsResultsWithoutLocalOcr()
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var (lease, _, _) = await Admit(); var initial = (await Begin(lease)).Execution!;
        var prepared = await store.SaveAsync(lease, initial.Revision, initial.Progress with { Phase = ProviderExecutionPhase.Prepared },
            [new(ProviderPayloadKind.PreparedInput, "synthetic"u8.ToArray()),
             new(ProviderPayloadKind.PreparedEvidence, JsonSerializer.SerializeToUtf8Bytes(new CloudPreparationCheckpoint(1, [1], true)))]);
        Assert.Equal(ProviderWriteDisposition.Applied, prepared.Disposition);
        var directory = Path.Combine(Path.GetTempPath(), "sd6-adi-native-coordinator-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory); File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var key = Path.Combine(directory, "dummy-key"); File.WriteAllText(key, "dummy-offline-key"); File.SetUnixFileMode(key, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var options = new AzureDocumentIntelligenceOptions
            { Endpoint = "https://synthetic-resource.example.test", AllowedEndpointHosts = ["synthetic-resource.example.test"], ResourceAlias = "synthetic-resource",
                ApiKeyFile = key, SubmissionTimeoutSeconds = 5, RequestTimeoutSeconds = 5 };
            var operation = Guid.NewGuid(); var calls = new List<string>();
            CloudDocumentExecution Coordinator(AzureDocumentClient client) => new(new PostgresProviderExecutionStore(new PostgresDatabase(runtime), contracts),
                client, new(2000, 1000), new(1000, 2000, 2000), new(TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(10)));
            using (var first = await AzureDocumentClient.CreateAsync(options, new NativeHandler(request =>
            {
                calls.Add(request.Method.Method);
                var response = new HttpResponseMessage(System.Net.HttpStatusCode.Accepted);
                response.Headers.Add("Operation-Location", $"https://synthetic-resource.example.test/documentintelligence/documentModels/prebuilt-read/analyzeResults/{operation:D}?api-version=2024-11-30");
                return response;
            }))) Assert.Equal(CloudAdvanceDisposition.Deferred, (await Coordinator(first).AdvanceAsync(lease)).Disposition);
            Assert.Equal(JobState.Pending, (await jobs.ReadAsync(lease.Job))!.State);
            Assert.Equal(operation, (await store.ReadAsync(lease.Job))!.Progress.OperationId);
            using var recovered = await AzureDocumentClient.CreateAsync(options, new NativeHandler(request =>
            {
                calls.Add(request.Method.Method); Assert.Contains(operation.ToString("D"), request.RequestUri!.AbsolutePath);
                return request.RequestUri.AbsolutePath.EndsWith("/pdf", StringComparison.Ordinal)
                    ? new(System.Net.HttpStatusCode.OK) { Content = new StringContent("%PDF-synthetic", System.Text.Encoding.UTF8, "application/pdf") }
                    : new(System.Net.HttpStatusCode.OK) { Content = new StringContent("{\"status\":\"succeeded\",\"analyzeResult\":{\"modelId\":\"prebuilt-read\",\"apiVersion\":\"2024-11-30\",\"content\":\" synthetic text \",\"pages\":[{\"pageNumber\":1}]}}", System.Text.Encoding.UTF8, "application/json") };
            }));
            await Task.Delay(20);
            var secondLease = (await jobs.TryAcquireAsync(lease.Job, "recovered-worker"))!;
            Assert.Equal(CloudAdvanceDisposition.Deferred, (await Coordinator(recovered).AdvanceAsync(secondLease)).Disposition);
            var thirdLease = (await jobs.TryAcquireAsync(lease.Job, "finalizing-worker"))!;
            Assert.Equal(CloudAdvanceDisposition.ResultReady, (await Coordinator(recovered).AdvanceAsync(thirdLease)).Disposition);
            Assert.Equal(new[] { "POST", "GET", "GET" }, calls);
            Assert.Equal("synthetic text", System.Text.Encoding.UTF8.GetString(await store.ReadPayloadAsync(lease.Job, ProviderPayloadKind.ResultText)));
            Assert.NotEmpty(await store.ReadPayloadAsync(lease.Job, ProviderPayloadKind.ResultPdf));
            Assert.Equal(ProviderWriteDisposition.LeaseLost, (await store.SaveAsync(lease, initial.Revision, initial.Progress, [])).Disposition);
            Assert.Equal(0L, Convert.ToInt64(await Scalar("SELECT count(*) FROM ocr_service.outbox"))); // Artifact qualification/publication is a later shared step.
        }
        finally { Directory.Delete(directory, true); }
    }

    private sealed class NativeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }

    [Fact]
    public async Task ResourcePacingAndRetryAfterSurviveGateRecreation()
    {
        var (lease, _, _) = await Admit(); var state = (await Begin(lease)).Execution!;
        var azure = new AzureDocumentIntelligenceOptions { Endpoint = "https://synthetic-resource.example.test/", ResourceAlias = "synthetic-resource" };
        var options = new CloudExecutionOptions();
        CloudRequestGate Gate() => new(new PostgresDatabase(runtime), azure, options);
        Assert.Null(await Gate().ReserveAsync(state, true, CancellationToken.None));
        Assert.NotNull(await Gate().ReserveAsync(state, true, CancellationToken.None));
        var now = DateTimeOffset.UtcNow;
        await Gate().ObserveAsync(new(AzureCallDisposition.Rejected, Failure: AzureFailureKind.Throttled,
            HttpStatus: 429, RetryAfter: TimeSpan.FromSeconds(10)), CancellationToken.None);
        Assert.True(await Gate().ReserveAsync(state, false, CancellationToken.None) >= now.AddSeconds(10));
    }

    [Fact]
    public async Task AuthenticationLatchRequiresExplicitCredentialRevisionAndNeverResubmitsByRestart()
    {
        var (lease, _, _) = await Admit(); var state = (await Begin(lease)).Execution!;
        var azure = new AzureDocumentIntelligenceOptions { Endpoint = "https://synthetic-resource.example.test/", ResourceAlias = "synthetic-resource" };
        var options = new CloudExecutionOptions();
        var gate = new CloudRequestGate(new PostgresDatabase(runtime), azure, options);
        Assert.Null(await gate.ReserveAsync(state, true, CancellationToken.None));
        await gate.ObserveAsync(new(AzureCallDisposition.Rejected, Failure: AzureFailureKind.Authentication, HttpStatus: 401), CancellationToken.None);
        Assert.NotNull(await new CloudRequestGate(new PostgresDatabase(runtime), azure, options).ReserveAsync(state, false, CancellationToken.None));
        Assert.Null(await new CloudRequestGate(new PostgresDatabase(runtime), azure, new() { CredentialRevision = 2 }).ReserveAsync(state, false, CancellationToken.None));
    }

    private Task<ProviderWriteResult> Begin(ExecutionLease lease) => store.BeginAsync(lease, Binding, Limits, 3000);
    private async Task<ProviderExecutionSnapshot> Prepared(ExecutionLease lease)
    {
        var start = (await Begin(lease)).Execution!;
        return (await store.SaveAsync(lease, start.Revision, start.Progress with { Phase = ProviderExecutionPhase.Prepared },
            [new(ProviderPayloadKind.PreparedEvidence, "{}"u8.ToArray())])).Execution!;
    }
    private async Task<(ExecutionLease Lease, string Request, string Completed)> Admit()
    {
        var request = vector["request"]!.DeepClone(); var completed = vector["completed"]!.DeepClone();
        request["event_id"] = Guid.NewGuid().ToString(); completed["causation_id"] = request["event_id"]!.DeepClone(); var id = Guid.NewGuid();
        request["request_id"] = id.ToString(); completed["request_id"] = id.ToString();
        completed["event_id"] = Guid.NewGuid().ToString();
        var body = request.ToJsonString(); var admitted = await jobs.AdmitAsync(body);
        Assert.Equal(AdmissionDisposition.Admitted, admitted.Disposition);
        return ((await jobs.TryAcquireAsync(admitted.Job!.Key, "test-worker"))!, body, completed.ToJsonString());
    }
    private async Task<object?> Scalar(string sql)
    {
        await using var connection = new NpgsqlConnection(adminConnection); await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection); return await command.ExecuteScalarAsync();
    }
    private static DatabaseOptions Options(string connection, string role) => new()
    { ConnectionString = connection, RuntimeRole = role, AllowUnencryptedIsolatedDatabase = true, IsolatedSynthetic = true, MaximumPoolSize = 5 };
    // Only the DB protocol is under test. Actual artifact durability/backup verification is a separate release gate.
    private sealed class SyntheticCleanupVerifier : IProviderCheckpointCleanupVerifier
    {
        public Task<bool> VerifyAsync(JobKey job, string outcomeBody, IReadOnlyList<ProviderPayloadDescriptor> payloads,
            CancellationToken cancellationToken) => Task.FromResult(true);
    }
    private static string FindContracts()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "OcrService.sln"))) return Path.Combine(directory.FullName, "contracts");
            directory = directory.Parent;
        }
        throw new InvalidOperationException("Independent contract distribution missing.");
    }
}
