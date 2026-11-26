using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OcrService.Application.Artifacts;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;
using OcrService.Application.Jobs;
using OcrService.Application.Providers;
using PaperlessAcl.Contracts;

namespace OcrService.Application.Tests;

public sealed class G5CloudExecutionTests
{
    [Fact]
    public async Task DeferredCloudStepNeverCommitsReleasesHoldsOrInvokesLocalOcr()
    {
        var test = new Fixture { Deferred = true };
        var result = await test.Execution().ExecuteAsync(test.Lease, Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.Equal(CompletionDisposition.Deferred, result);
        Assert.Null(test.Outcome);
        Assert.Equal(0, test.Releases);
        Assert.Equal(0, test.Writes);
        Assert.All(test.Holders, h => Assert.StartsWith("cloud-", h));
        Assert.DoesNotContain(test.Lease.Token.ToString("N"), string.Join(',', test.Holders));
    }

    [Fact]
    public async Task CloudSourceTextUsesExistingArtifactsAndBoundTerminalOutcome()
    {
        var test = new Fixture();
        Assert.Equal(CompletionDisposition.Completed,
            await test.Execution().ExecuteAsync(test.Lease, Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(1)));
        Assert.NotNull(test.Outcome);
        Assert.Equal(1, test.Writes);
        using var result = JsonDocument.Parse(test.Outcome);
        Assert.Equal("OcrCompleted", result.RootElement.GetProperty("event_type").GetString());
        Assert.Equal("extraction", result.RootElement.GetProperty("payload").GetProperty("processor_kind").GetString());
        Assert.False(result.RootElement.GetProperty("payload").GetProperty("archive").GetProperty("present").GetBoolean());
        Assert.Equal(G5Contracts.CloudSchemaId, result.RootElement.GetProperty("schema_id").GetString());
    }

    [Fact]
    public async Task UnsupportedCloudOutputBecomesCompatibleFailureWithoutPublishingMissingArtifacts()
    {
        var test = new Fixture { MissingResult = true };
        Assert.Equal(CompletionDisposition.Completed,
            await test.Execution().ExecuteAsync(test.Lease, Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(1)));
        using var result = JsonDocument.Parse(test.Outcome!);
        Assert.Equal("OcrFailed", result.RootElement.GetProperty("event_type").GetString());
        Assert.Equal(0, test.Writes);
    }

    [Fact]
    public async Task InvalidProviderMetadataCannotEscapeAsACompletedOutcomeOrKillTheWorker()
    {
        var test = new Fixture { InvalidMetadata = true, UseCheckpoint = true };
        Assert.Equal(CompletionDisposition.Completed,
            await test.Execution().ExecuteAsync(test.Lease, Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(1)));
        using var outcome = JsonDocument.Parse(test.Outcome!);
        Assert.Equal("OcrFailed", outcome.RootElement.GetProperty("event_type").GetString());
        Assert.Equal("OCR_INVALID_OUTPUT", outcome.RootElement.GetProperty("payload").GetProperty("safe_code").GetString());
        Assert.Equal(ProviderExecutionFailure.InvalidResponse, test.CloudState?.Progress.LastFailure);
    }

    private sealed class Fixture : IJobStore, IArtifactStore, IProviderExecution, IOcrProcessor, IProviderExecutionStore
    {
        public bool Deferred { get; init; }
        public bool MissingResult { get; init; }
        public bool InvalidMetadata { get; init; }
        public bool UseCheckpoint { get; init; }
        public ProviderExecutionSnapshot? CloudState { get; private set; }
        public string? Outcome { get; private set; }
        public int Writes { get; private set; }
        public int Releases { get; private set; }
        public List<string> Holders { get; } = [];
        public G5Contracts Contracts { get; }
        public string Body { get; }
        public ExecutionLease Lease { get; }
        private readonly byte[] input = Encoding.UTF8.GetBytes("synthetic source text");
        public Fixture()
        {
            var catalog = Path.Combine(AppContext.BaseDirectory, "catalog");
            var pin = new string('e', 64);
            Contracts = G5Contracts.ForCloud(catalog, [new(new("azure-document-intelligence", 1, pin), pin)]);
            var value = JsonNode.Parse(File.ReadAllText(Path.Combine(catalog, "vectors/g5.v6.json")))!["request"]!;
            value["snapshot"]!["execution_policy"]!["manifest_digest"] = pin;
            value["snapshot"]!["engine_manifest"]!["digest"] = pin;
            value["snapshot"]!["required_outputs"]!["archive_intent"] = false;
            value["snapshot"]!["document_options"]!["archive_policy"] = "text-only";
            value["snapshot"]!["document_options"]!["file_name"] = "synthetic.txt";
            value["options_digest"] = Contracts.ReadSnapshot(value["snapshot"]!.ToJsonString()).OptionsDigest;
            value["checksum"]!["digest"] = Hash(input);
            value["payload"]!["input"]!["digest"] = Hash(input);
            value["payload"]!["input"]!["byte_length"] = input.Length;
            value["payload"]!["input"]!["media_type"] = "text/plain";
            Body = Contracts.Read(value.ToJsonString());
            var key = new G5JobEventContracts(Contracts).ReadRequest(Body).Job;
            Lease = new(key, Guid.NewGuid(), "synthetic-worker", DateTimeOffset.UtcNow.AddMinutes(1), 1);
        }
        public G5JobExecution Execution() => new(this, new(Contracts), new(Contracts, this, this, cloud: this), this,
            new DeliveryOptions { MaximumDeliveryCount = 3, MaximumPublicationAttempts = 3, PublicationBackoffMilliseconds = 10 }, UseCheckpoint ? this : null);
        Task<ProviderExecutionSnapshot?> IProviderExecutionStore.ReadAsync(JobKey key, CancellationToken ct)
        {
            CloudState ??= new(key, new(new("azure-document-intelligence", 1, new string('e', 64), new string('e', 64)), "synthetic", "prebuilt-read", "2024-11-30"),
                new(1, 10, 3), DateTimeOffset.UtcNow.AddMinutes(1), new(ProviderExecutionPhase.ResultReady, DateTimeOffset.UtcNow),
                1, 1024, 0, 1024, "cloud-in", "cloud-out", false, false, []);
            return Task.FromResult<ProviderExecutionSnapshot?>(CloudState);
        }
        public Task<ProviderWriteResult> SaveAsync(ExecutionLease lease, long revision, ProviderProgress progress,
            IReadOnlyList<ProviderPayloadWrite> payloads, bool releaseLease, CancellationToken ct)
        { CloudState = CloudState! with { Progress = progress }; return Task.FromResult(new ProviderWriteResult(ProviderWriteDisposition.Applied, CloudState)); }
        public Task<ProviderWriteResult> BeginAsync(ExecutionLease lease, ProviderExecutionBinding binding, ProviderExecutionLimits limits, long bytes, CancellationToken ct) => throw new NotSupportedException();
        public Task<byte[]> ReadPayloadAsync(JobKey key, ProviderPayloadKind kind, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<JobKey>> ListDueAsync(int maximum, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<JobKey>> ListCleanupCandidatesAsync(int maximum, CancellationToken ct) => throw new NotSupportedException();
        public Task<ProviderWriteResult> MarkCleanupEligibleAsync(JobKey key, long revision, CancellationToken ct) => throw new NotSupportedException();
        public Task<ProviderWriteResult> CleanupAsync(JobKey key, long revision, CancellationToken ct) => throw new NotSupportedException();
        public Task<OcrResult> AdvanceAsync(ExecutionLease lease, OcrInput original, OcrOptions options, CancellationToken ct) =>
            Deferred ? throw new ProviderDeferredException() : Task.FromResult(new OcrResult("synthetic source text", null,
                MissingResult ? null : new("text/plain", InvalidMetadata ? "invalid-date" : null, [], null, null, null, null, "text_extraction")));
        public Task<OcrResult> ProcessAsync(byte[] bytes, string media, OcrOptions? options = null, CancellationToken ct = default) =>
            throw new InvalidOperationException("Cloud constructed or invoked local OCR.");
        public Task<AdmissionResult> AdmitAsync(string body, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<JobSnapshot?> ReadAsync(JobKey key, CancellationToken ct = default) => Task.FromResult<JobSnapshot?>(new(key, Body, JobState.Leased, 1, Lease, null));
        public Task<ExecutionLease?> TryAcquireAsync(JobKey key, string owner, CancellationToken ct = default) => Task.FromResult<ExecutionLease?>(Lease);
        public Task<ExecutionLease?> RenewAsync(ExecutionLease lease, CancellationToken ct = default) => Task.FromResult<ExecutionLease?>(Lease);
        public Task<CompletionDisposition> CompleteAsync(ExecutionLease lease, string outcome, CancellationToken ct = default)
        { Outcome = outcome; return Task.FromResult(CompletionDisposition.Completed); }
        public Task AcquireHoldAsync(Guid id, string holder, ArtifactHoldRole role, CancellationToken ct)
        { Holders.Add(holder); return Task.CompletedTask; }
        public Task ReleaseHoldAsync(Guid id, string holder, CancellationToken ct)
        { Releases++; return Task.CompletedTask; }
        public Task<byte[]> ReadInputAsync(Guid id, JsonElement descriptor, string holder, CancellationToken ct) => Task.FromResult(input);
        public Task<byte[]> ReadInputAsync(Guid id, JsonElement descriptor, string holder, string schema, CancellationToken ct) => Task.FromResult(input);
        public Task<JsonElement> WriteOutputAsync(Guid id, string role, ReadOnlyMemory<byte> content, string holder, CancellationToken ct)
        {
            Writes++;
            return Task.FromResult(JsonSerializer.SerializeToElement(new { artifact_id = Guid.NewGuid().ToString(), role,
                media_type = role == "text" ? "text/plain" : "application/pdf", byte_length = content.Length, digest = Hash(content.Span) }));
        }
        private static string Hash(ReadOnlySpan<byte> content) => Convert.ToHexStringLower(SHA256.HashData(content));
    }
}
