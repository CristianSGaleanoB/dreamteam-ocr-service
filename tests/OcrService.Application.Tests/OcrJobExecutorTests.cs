using OcrEventContracts = PaperlessAcl.Contracts.G5Contracts;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using OcrService.Application.Artifacts;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;
using OcrService.Application.Jobs;
using PaperlessAcl.Contracts;

namespace OcrService.Application.Tests;

public sealed class OcrJobExecutorTests
{
    private readonly OcrEventContracts contracts;
    private readonly Store jobs;
    private readonly Artifacts artifacts;
    private readonly Engine engine;
    private readonly List<string> calls = [];
    private readonly Guid outcomeId = Guid.NewGuid();
    private DateTimeOffset executionDeadline = DateTimeOffset.UtcNow.AddMinutes(1);
    private readonly DeliveryOptions options = new()
        { MaximumPublicationAttempts = 3, MaximumDeliveryCount = 3, PublicationBackoffMilliseconds = 10, LeaseRenewalMilliseconds = 10 };

    public OcrJobExecutorTests()
    {
        var catalog = Path.Combine(AppContext.BaseDirectory, "catalog");
        using var vectors = JsonDocument.Parse(File.ReadAllText(Path.Combine(catalog, "vectors/g5.v2.json")));
        contracts = new(catalog, vectors.RootElement.GetProperty("engine_digest").GetString()!);
        var raw = vectors.RootElement.GetProperty("cases").EnumerateArray()
            .Single(c => c.GetProperty("id").GetString() == "valid-request").GetProperty("raw").GetString()!;
        var value = JsonNode.Parse(raw)!;
        artifacts = new(calls);
        value["checksum"]!["digest"] = Digest(artifacts.Input);
        value["payload"]!["input"]!["digest"] = Digest(artifacts.Input);
        value["payload"]!["input"]!["byte_length"] = artifacts.Input.Length;
        var request = contracts.Read(value.ToJsonString());
        var key = new OcrJobEventContracts(contracts).ReadRequest(request).Job;
        var lease = new ExecutionLease(key, Guid.NewGuid(), "test-worker", DateTimeOffset.UtcNow.AddMinutes(1), 1);
        jobs = new(new(key, request, JobState.Leased, 1, lease, null), calls);
        engine = new(calls);
    }

    private OcrJobExecutor Executor() => new(jobs, new(contracts), new(contracts, artifacts, engine), artifacts, options);
    private Task<CompletionDisposition> Run(CancellationToken ct = default) => Executor().ExecuteAsync(jobs.OriginalLease, outcomeId, executionDeadline, ct);
    private static string Digest(ReadOnlySpan<byte> content) => Convert.ToHexStringLower(SHA256.HashData(content));

    [Fact]
    public async Task DocumentJpegDuplicateReusesCommittedOutcomeWithoutRepeatingProcessing()
    {
        using var vector = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "catalog/vectors/g5.v4.json")));
        var request = JsonNode.Parse(vector.RootElement.GetProperty("request").GetRawText())!;
        request["request_id"] = jobs.OriginalLease.Job.RequestId.ToString();
        artifacts.Input = Convert.FromBase64String(vector.RootElement.GetProperty("input_content_base64").GetString()!);
        jobs.Snapshot = jobs.Snapshot! with { RequestBody = contracts.Read(request.ToJsonString()) };
        Assert.Equal(CompletionDisposition.Completed, await Run());
        var committed = jobs.Outcome;
        Assert.True(calls.IndexOf("release:producer") > calls.IndexOf("commit"));
        Assert.Equal(CompletionDisposition.Duplicate, await Run());
        Assert.Equal(committed, jobs.Outcome);
        Assert.Equal(1, engine.Executions);
    }

    [Fact]
    public async Task GeneralTextOnlyOutcomeCommitsBeforeHoldReleaseAndReplaysWithoutAnotherExecution()
    {
        using var vector = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "catalog/vectors/g5.v3.json")));
        var request = JsonNode.Parse(jobs.Snapshot!.RequestBody)!;
        request["schema_id"] = OcrEventContracts.GeneralSchemaId;
        request["event_version"] = 4;
        request["snapshot"] = JsonNode.Parse(vector.RootElement.GetProperty("request").GetProperty("snapshot").GetRawText());
        request["snapshot"]!["required_outputs"]!["archive_intent"] = false;
        request["options_digest"] = contracts.ReadSnapshot(request["snapshot"]!.ToJsonString()).OptionsDigest;
        jobs.Snapshot = jobs.Snapshot with { RequestBody = contracts.Read(request.ToJsonString()) };
        Assert.Equal(CompletionDisposition.Completed, await Run());
        var committed = jobs.Outcome;
        using var outcome = JsonDocument.Parse(committed!);
        Assert.False(outcome.RootElement.GetProperty("payload").GetProperty("archive").GetProperty("present").GetBoolean());
        Assert.True(calls.IndexOf("release:producer") > calls.IndexOf("commit"));
        Assert.Equal(CompletionDisposition.Duplicate, await Run());
        Assert.Equal(committed, jobs.Outcome);
        Assert.Equal(1, engine.Executions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Commits_success_or_failure_before_releasing_lease_scoped_holds(bool fail)
    {
        engine.Failure = fail ? new OcrProcessingException("processing_failed", "OCR_ENGINE_FAILED", false) : null;
        Assert.Equal(CompletionDisposition.Completed, await Run());
        Assert.Equal(1, engine.Executions);
        Assert.True(calls.IndexOf("commit") > calls.IndexOf("engine"));
        Assert.True(calls.IndexOf("release:processing") > calls.IndexOf("commit"));
        Assert.True(calls.IndexOf("release:producer") > calls.IndexOf("commit"));
        Assert.Equal(2, artifacts.Releases.Count);
        Assert.All(artifacts.Acquisitions, h => Assert.Contains(jobs.OriginalLease.Token.ToString("N"), h.Holder));
        using var outcome = JsonDocument.Parse(jobs.Outcome!);
        Assert.Equal(fail ? "OcrFailed" : "OcrCompleted", outcome.RootElement.GetProperty("event_type").GetString());
        Assert.Equal(outcomeId.ToString(), outcome.RootElement.GetProperty("event_id").GetString());
    }

    [Fact]
    public async Task Duplicate_terminal_job_never_executes_or_releases_previous_holds()
    {
        await Run();
        calls.Clear(); artifacts.Releases.Clear(); artifacts.Acquisitions.Clear();
        Assert.Equal(CompletionDisposition.Duplicate, await Run());
        Assert.Equal(1, engine.Executions);
        Assert.Empty(artifacts.Releases);
        Assert.Empty(artifacts.Acquisitions);
        Assert.DoesNotContain("commit", calls);
    }

    [Fact]
    public async Task Initial_lease_loss_performs_no_artifact_or_engine_IO()
    {
        jobs.LoseAtRenewal = 1;
        Assert.Equal(CompletionDisposition.LeaseLost, await Run());
        Assert.Empty(artifacts.Acquisitions);
        Assert.Equal(0, engine.Executions);
        Assert.DoesNotContain("commit", calls);
    }

    [Fact]
    public async Task Renewal_loss_cancels_engine_and_retains_holds_without_terminal_commit()
    {
        jobs.LoseAtRenewal = 2;
        engine.Wait = true;
        Assert.Equal(CompletionDisposition.LeaseLost, await Run().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(engine.Cancelled);
        Assert.Empty(artifacts.Releases);
        Assert.DoesNotContain("commit", calls);
    }

    [Fact]
    public async Task Renewal_storage_failure_cancels_execution_and_is_not_hidden_as_success()
    {
        jobs.RenewalFailure = new OcrStorageException(StorageFailureKind.Unavailable);
        engine.Wait = true;
        Assert.Same(jobs.RenewalFailure, await Assert.ThrowsAsync<OcrStorageException>(() => Run().WaitAsync(TimeSpan.FromSeconds(5))));
        Assert.True(engine.Cancelled);
        Assert.Empty(artifacts.Releases);
        Assert.DoesNotContain("commit", calls);
    }

    [Theory]
    [InlineData(CompletionDisposition.LeaseLost)]
    [InlineData(CompletionDisposition.Conflict)]
    public async Task Uncommitted_completion_retains_both_holds(CompletionDisposition result)
    {
        jobs.Completion = result;
        Assert.Equal(result, await Run());
        Assert.Empty(artifacts.Releases);
        Assert.Equal(2, artifacts.Acquisitions.Count);
    }

    [Fact]
    public async Task Unknown_commit_retains_holds_and_propagates_original_identity_for_reconciliation()
    {
        jobs.CommitFailure = new OcrStorageException(StorageFailureKind.OutcomeUnknown);
        Assert.Same(jobs.CommitFailure, await Assert.ThrowsAsync<OcrStorageException>(() => Run()));
        Assert.Empty(artifacts.Releases);
        Assert.Equal(jobs.OriginalLease, jobs.CommittedLease);
    }

    [Fact]
    public async Task Caller_cancellation_stops_engine_without_committing_or_releasing_holds()
    {
        using var cancelled = new CancellationTokenSource();
        engine.Wait = true;
        var execution = Run(cancelled.Token);
        await engine.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
        Assert.Empty(artifacts.Releases);
        Assert.DoesNotContain("commit", calls);
    }

    [Fact]
    public async Task Precancelled_execution_does_not_read_storage()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(new CancellationToken(true)));
        Assert.Empty(calls);
    }

    [Fact]
    public async Task Failed_hold_acquisition_never_runs_engine_or_releases_unconfirmed_holds()
    {
        artifacts.FailProducer = true;
        await Assert.ThrowsAsync<ArtifactException>(() => Run());
        Assert.Equal(0, engine.Executions);
        Assert.Empty(artifacts.Releases);
        Assert.DoesNotContain("commit", calls);
    }

    [Fact]
    public async Task Missing_or_foreign_lease_cannot_execute()
    {
        jobs.Snapshot = null;
        Assert.Equal(CompletionDisposition.LeaseLost, await Run());
        Assert.Empty(artifacts.Acquisitions);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("token")]
    [InlineData("owner")]
    [InlineData("missing-lease")]
    public async Task A_foreign_or_unleased_snapshot_cannot_start_processing(string change)
    {
        jobs.Snapshot = change switch
        {
            "pending" => jobs.Snapshot! with { State = JobState.Pending, Lease = null },
            "token" => jobs.Snapshot! with { Lease = jobs.OriginalLease with { Token = Guid.NewGuid() } },
            "missing-lease" => jobs.Snapshot! with { Lease = null },
            _ => jobs.Snapshot! with { Lease = jobs.OriginalLease with { Owner = "other-worker" } }
        };
        Assert.Equal(CompletionDisposition.LeaseLost, await Run());
        Assert.Equal(0, jobs.Renewals);
        Assert.Empty(artifacts.Acquisitions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Outcome_identity_is_validated_before_acquiring_holds(bool empty)
    {
        using var request = JsonDocument.Parse(jobs.Snapshot!.RequestBody);
        var id = empty ? Guid.Empty : Guid.Parse(request.RootElement.GetProperty("event_id").GetString()!);
        Assert.Equal("CAUSATION_BINDING", (await Assert.ThrowsAsync<ContractException>(() =>
            Executor().ExecuteAsync(jobs.OriginalLease, id, executionDeadline))).Code);
        Assert.Empty(artifacts.Acquisitions);
    }

    [Fact]
    public async Task Foreign_job_or_corrupt_terminal_state_is_not_accepted_as_a_duplicate()
    {
        var saved = jobs.Snapshot!;
        jobs.Snapshot = saved with { Key = new(Guid.NewGuid(), 1) };
        Assert.Equal("EXECUTION_BINDING", (await Assert.ThrowsAsync<ContractException>(() => Run())).Code);
        jobs.Snapshot = saved with { State = JobState.Completed, Lease = null, OutcomeBody = null };
        Assert.Equal("EXECUTION_BINDING", (await Assert.ThrowsAsync<ContractException>(() => Run())).Code);
        Assert.Empty(artifacts.Acquisitions);
    }

    [Fact]
    public async Task Invalid_delivery_configuration_performs_no_storage_access()
    {
        options.MaximumPublicationAttempts = 0;
        await Assert.ThrowsAsync<ArgumentException>(() => Run());
        Assert.Empty(calls);
    }

    [Fact]
    public async Task Stored_request_identity_must_match_the_execution_lease()
    {
        var changed = JsonNode.Parse(jobs.Snapshot!.RequestBody)!;
        changed["request_id"] = Guid.NewGuid().ToString();
        jobs.Snapshot = jobs.Snapshot with { RequestBody = contracts.Read(changed.ToJsonString()) };
        Assert.Equal("EXECUTION_BINDING", (await Assert.ThrowsAsync<ContractException>(() => Run())).Code);
        Assert.Empty(artifacts.Acquisitions);
    }

    [Fact]
    public async Task Unbound_stored_terminal_is_not_a_valid_duplicate()
    {
        await Run();
        var changed = JsonNode.Parse(jobs.Snapshot!.OutcomeBody!)!;
        changed["correlation_id"] = Guid.NewGuid().ToString();
        jobs.Snapshot = jobs.Snapshot with { OutcomeBody = changed.ToJsonString() };
        calls.Clear();
        Assert.Equal("RESULT_BINDING", (await Assert.ThrowsAsync<ContractException>(() => Run())).Code);
        Assert.Equal(["read"], calls);
    }

    [Fact]
    public async Task Unclassified_processor_cancellation_propagates_without_terminal_or_release()
    {
        engine.Failure = new OperationCanceledException();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run());
        Assert.DoesNotContain("commit", calls);
        Assert.Empty(artifacts.Releases);
    }

    [Fact]
    public async Task Healthy_heartbeat_renews_one_lease_until_the_single_execution_completes()
    {
        engine.Wait = true;
        jobs.OnRenewal = count => { if (count >= 3) engine.Finish.TrySetResult(); };
        Assert.Equal(CompletionDisposition.Completed, await Run().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(jobs.Renewals >= 3);
        Assert.False(engine.Cancelled);
        Assert.Equal(1, engine.Executions);
        Assert.Equal(2, artifacts.Releases.Count);
    }

    [Fact]
    public async Task Confirmed_duplicate_completion_can_release_only_this_executions_holds()
    {
        jobs.Completion = CompletionDisposition.Duplicate;
        Assert.Equal(CompletionDisposition.Duplicate, await Run());
        Assert.Equal(2, artifacts.Releases.Count);
        Assert.All(artifacts.Releases, holder => Assert.Contains(jobs.OriginalLease.Token.ToString("N"), holder));
    }

    [Fact]
    public async Task Postcommit_hold_release_failure_does_not_repeat_processing_on_redelivery()
    {
        artifacts.FailRelease = true;
        await Assert.ThrowsAsync<ArtifactException>(() => Run());
        Assert.Equal(JobState.Completed, jobs.Snapshot!.State);
        Assert.Equal(CompletionDisposition.Duplicate, await Run());
        Assert.Equal(1, engine.Executions);
    }

    [Fact]
    public async Task Expired_retained_deadline_commits_failure_without_artifact_reads_or_engine_execution()
    {
        executionDeadline = DateTimeOffset.UtcNow.AddSeconds(-1);
        Assert.Equal(CompletionDisposition.Completed, await Run());
        Assert.Equal(0, engine.Executions);
        Assert.DoesNotContain("input", calls);
        AssertDeadlineFailure();
        Assert.Equal(2, artifacts.Releases.Count);
        Assert.Equal(CompletionDisposition.Duplicate, await Run());
        Assert.Equal(0, engine.Executions);
    }

    [Theory]
    [InlineData(15, "OcrFailed")]
    [InlineData(120, "OcrCompleted")]
    public async Task Sixteen_second_pdf_work_respects_saved_budget_and_reuses_durable_outcome(int seconds, string eventType)
    {
        var request = JsonNode.Parse(jobs.Snapshot!.RequestBody)!;
        request["payload"]!["deadline_seconds"] = seconds;
        jobs.Snapshot = jobs.Snapshot with { RequestBody = contracts.Read(request.ToJsonString()) };
        executionDeadline = DateTimeOffset.UtcNow.AddSeconds(seconds);
        engine.Wait = true;
        var finish = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(16));
            engine.Finish.TrySetResult();
        });
        Assert.Equal(CompletionDisposition.Completed, await Run().WaitAsync(TimeSpan.FromSeconds(40)));
        await finish;
        using var outcome = JsonDocument.Parse(jobs.Outcome!);
        Assert.Equal(eventType, outcome.RootElement.GetProperty("event_type").GetString());
        if (seconds == 15) AssertDeadlineFailure();
        Assert.Equal(CompletionDisposition.Duplicate, await Run());
        Assert.Equal(1, engine.Executions);
        Assert.True(calls.IndexOf("release:producer") > calls.IndexOf("commit"));
    }

    [Fact]
    public async Task Remaining_retained_budget_cancels_engine_but_keeps_ownership_for_terminal_commit()
    {
        executionDeadline = DateTimeOffset.UtcNow.AddSeconds(1);
        engine.Wait = true;
        Assert.Equal(CompletionDisposition.Completed, await Run().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(engine.Cancelled);
        AssertDeadlineFailure();
        Assert.Equal(2, artifacts.Releases.Count);
        Assert.True(calls.IndexOf("release:producer") > calls.IndexOf("commit"));
    }

    [Fact]
    public async Task Retry_after_unknown_commit_cannot_restart_engine_with_an_expired_original_budget()
    {
        executionDeadline = DateTimeOffset.UtcNow.AddSeconds(2);
        jobs.CommitFailure = new OcrStorageException(StorageFailureKind.OutcomeUnknown);
        await Assert.ThrowsAsync<OcrStorageException>(() => Run());
        Assert.Equal(1, engine.Executions);
        jobs.CommitFailure = null;
        var remaining = executionDeadline - DateTimeOffset.UtcNow;
        if (remaining > TimeSpan.Zero) await Task.Delay(remaining);
        Assert.Equal(CompletionDisposition.Completed, await Run());
        Assert.Equal(1, engine.Executions);
        AssertDeadlineFailure();
    }

    private void AssertDeadlineFailure()
    {
        using var outcome = JsonDocument.Parse(jobs.Outcome!);
        var value = outcome.RootElement;
        Assert.Equal("OcrFailed", value.GetProperty("event_type").GetString());
        Assert.Equal(outcomeId.ToString(), value.GetProperty("event_id").GetString());
        Assert.Equal(jobs.OriginalLease.Job.RequestId.ToString(), value.GetProperty("request_id").GetString());
        var payload = value.GetProperty("payload");
        Assert.Equal("deadline_exceeded", payload.GetProperty("category").GetString());
        Assert.Equal("OCR_DEADLINE_EXCEEDED", payload.GetProperty("safe_code").GetString());
        Assert.False(payload.GetProperty("retryable").GetBoolean());
    }

    private sealed class Store(JobSnapshot snapshot, List<string> calls) : IJobStore
    {
        public ExecutionLease OriginalLease { get; } = snapshot.Lease!;
        public JobSnapshot? Snapshot = snapshot;
        public string? Outcome;
        public int Renewals;
        public int LoseAtRenewal;
        public OcrStorageException? RenewalFailure;
        public OcrStorageException? CommitFailure;
        public CompletionDisposition Completion = CompletionDisposition.Completed;
        public ExecutionLease? CommittedLease;
        public Action<int>? OnRenewal;
        public Task<JobSnapshot?> ReadAsync(JobKey key, CancellationToken cancellationToken = default)
        { calls.Add("read"); return Task.FromResult(Snapshot); }
        public Task<ExecutionLease?> RenewAsync(ExecutionLease lease, CancellationToken cancellationToken = default)
        {
            Renewals++;
            OnRenewal?.Invoke(Renewals);
            if (Renewals > 1 && RenewalFailure is not null) throw RenewalFailure;
            return Task.FromResult<ExecutionLease?>(LoseAtRenewal == Renewals ? null : lease);
        }
        public Task<CompletionDisposition> CompleteAsync(ExecutionLease lease, string body, CancellationToken cancellationToken = default)
        {
            calls.Add("commit"); CommittedLease = lease;
            if (CommitFailure is not null) throw CommitFailure;
            if (Completion is CompletionDisposition.Completed or CompletionDisposition.Duplicate)
            { Outcome = body; Snapshot = Snapshot! with { State = JobState.Completed, OutcomeBody = body, Lease = null }; }
            return Task.FromResult(Completion);
        }
        public Task<AdmissionResult> AdmitAsync(string body, CancellationToken cancellationToken = default) => throw new InvalidOperationException();
        public Task<ExecutionLease?> TryAcquireAsync(JobKey key, string owner, CancellationToken cancellationToken = default) => throw new InvalidOperationException();
    }

    private sealed class Artifacts(List<string> calls) : IArtifactStore
    {
        public byte[] Input = "%PDF synthetic execution unit fixture"u8.ToArray();
        public List<(string Holder, ArtifactHoldRole Role)> Acquisitions = [];
        public List<string> Releases = [];
        public bool FailProducer;
        public bool FailRelease;
        public Task AcquireHoldAsync(Guid requestId, string holderId, ArtifactHoldRole role, CancellationToken cancellationToken)
        {
            if (FailProducer && role == ArtifactHoldRole.ServiceProducer) throw new ArtifactException("ARTIFACT_STORAGE_UNAVAILABLE", true);
            if (!Acquisitions.Contains((holderId, role))) Acquisitions.Add((holderId, role));
            calls.Add("acquire:" + role);
            return Task.CompletedTask;
        }
        public Task ReleaseHoldAsync(Guid requestId, string holderId, CancellationToken cancellationToken)
        {
            if (FailRelease) throw new ArtifactException("ARTIFACT_STORAGE_UNAVAILABLE", true);
            Releases.Add(holderId);
            calls.Add("release:" + (Acquisitions.Single(h => h.Holder == holderId).Role == ArtifactHoldRole.ServiceProcessing ? "processing" : "producer"));
            return Task.CompletedTask;
        }
        public Task<byte[]> ReadInputAsync(Guid requestId, JsonElement inputArtifact, string holderId, CancellationToken cancellationToken)
        { calls.Add("input"); return Task.FromResult(Input); }
        public Task<JsonElement> WriteOutputAsync(Guid requestId, string role, ReadOnlyMemory<byte> content, string holderId, CancellationToken cancellationToken) =>
            Task.FromResult(JsonSerializer.SerializeToElement(new
            { artifact_id = Guid.NewGuid().ToString(), role, media_type = role == "text" ? "text/plain" : "application/pdf",
                byte_length = content.Length, digest = Digest(content.Span) }));
    }

    private sealed class Engine(List<string> calls) : IOcrProcessor
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Wait;
        public bool Cancelled;
        public int Executions;
        public Exception? Failure;
        public async Task<OcrResult> ProcessAsync(byte[] input, string mimeType, OcrOptions? options, CancellationToken cancellationToken)
        {
            calls.Add("engine"); Executions++; Started.TrySetResult();
            try { if (Wait) await Finish.Task.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) { Cancelled = true; throw; }
            if (Failure is not null) throw Failure;
            return new("synthetic unit output", "%PDF unit output"u8.ToArray());
        }
    }
}
