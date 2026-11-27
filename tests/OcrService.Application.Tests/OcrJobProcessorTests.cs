using OcrEventContracts = PaperlessAcl.Contracts.G5Contracts;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OcrService.Application.Artifacts;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;
using OcrService.Application.Jobs;
using PaperlessAcl.Contracts;

namespace OcrService.Application.Tests;

public sealed class OcrJobProcessorTests
{
    private readonly OcrEventContracts contracts;
    private readonly JsonObject request;
    private readonly RecordingArtifacts artifacts = new();
    private readonly RecordingProcessor engine = new();
    private readonly Guid eventId = Guid.NewGuid();

    public OcrJobProcessorTests()
    {
        var catalog = Path.Combine(AppContext.BaseDirectory, "catalog");
        using var vectors = JsonDocument.Parse(File.ReadAllText(Path.Combine(catalog, "vectors", "g5.v2.json")));
        contracts = new(catalog, vectors.RootElement.GetProperty("engine_digest").GetString()!);
        var raw = vectors.RootElement.GetProperty("cases").EnumerateArray()
            .Single(c => c.GetProperty("id").GetString() == "valid-request").GetProperty("raw").GetString()!;
        request = JsonNode.Parse(raw)!.AsObject();
        var digest = Convert.ToHexStringLower(SHA256.HashData(artifacts.Input));
        request["checksum"]!["digest"] = digest;
        request["payload"]!["input"]!["digest"] = digest;
        request["payload"]!["input"]!["byte_length"] = artifacts.Input.Length;
    }

    private Task<string> Run(CancellationToken ct = default) => new OcrJobProcessor(contracts, artifacts, engine)
        .ProcessAsync(request.ToJsonString(), eventId, "svc-processing", "svc-producer", ct);

    private void SnapshotChanged()
    {
        request["options_digest"] = contracts.ReadSnapshot(request["snapshot"]!.ToJsonString()).OptionsDigest;
    }

    private void UseGeneralProfile(bool archive = true)
    {
        using var vector = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "catalog", "vectors", "g5.v3.json")));
        request["schema_id"] = OcrEventContracts.GeneralSchemaId;
        request["event_version"] = 4;
        request["snapshot"] = JsonNode.Parse(vector.RootElement.GetProperty("request").GetProperty("snapshot").GetRawText());
        request["snapshot"]!["required_outputs"]!["archive_intent"] = archive;
        SnapshotChanged();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DocumentJpegPreservesInputIdentityThroughExistingOutcomeArtifacts(bool archive)
    {
        using var vector = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "catalog/vectors/g5.v4.json")));
        request.Clear();
        foreach (var property in vector.RootElement.GetProperty("request").EnumerateObject())
            request[property.Name] = JsonNode.Parse(property.Value.GetRawText());
        artifacts.Input = Convert.FromBase64String(vector.RootElement.GetProperty("input_content_base64").GetString()!);
        var original = artifacts.Input.ToArray();
        request["snapshot"]!["required_outputs"]!["archive_intent"] = archive;
        SnapshotChanged();
        var raw = await Run();
        Assert.Equal("image/jpeg", engine.MimeType);
        Assert.Equal(original, artifacts.Input);
        Assert.Same(artifacts.Input, engine.Input);
        using var outcome = JsonDocument.Parse(raw);
        Assert.Equal(archive, outcome.RootElement.GetProperty("payload").GetProperty("archive").GetProperty("present").GetBoolean());
        Assert.Equal("new", contracts.ValidateOutcome(request.ToJsonString(), raw, 1, Digest(original)));
        Assert.Equal("duplicate", contracts.ValidateOutcome(request.ToJsonString(), raw, 1, Digest(original), raw));
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    [Theory]
    [InlineData("auto", OcrMode.Auto)]
    [InlineData("redo", OcrMode.Redo)]
    [InlineData("force", OcrMode.Force)]
    [InlineData("off", OcrMode.Off)]
    public async Task GeneralOptionsReachExistingProcessorWithoutLosingLanguagesOrLimits(string mode, OcrMode expected)
    {
        UseGeneralProfile();
        request["snapshot"]!["effective_options"]!["mode"] = mode;
        SnapshotChanged();
        await Run();
        Assert.Equal(new OcrOptions(Mode: expected, Pages: 3, ImageDpi: 300, Rotate: true, Deskew: true,
            Clean: OcrClean.CleanFinal, MaxImagePixels: 25000000, Language: "eng+spa", OutputType: "pdfa-2"), engine.Options);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TextOnlyGeneralOutcomeUsesExistingArtifactAndBindingPipeline(bool engineProducedPdf)
    {
        UseGeneralProfile(archive: false);
        engine.Result = new("existing text", engineProducedPdf ? engine.Result.Archive : null);
        var raw = await Run();
        using var parsed = JsonDocument.Parse(raw);
        var archive = parsed.RootElement.GetProperty("payload").GetProperty("archive");
        Assert.False(archive.GetProperty("present").GetBoolean());
        Assert.False(archive.TryGetProperty("artifact", out _));
        Assert.Equal("text", Assert.Single(artifacts.Outputs).Role);
        Assert.False(engine.Options!.ProduceArchive);
        Assert.Equal("new", contracts.ValidateOutcome(request.ToJsonString(), raw, 1,
            request["checksum"]!["digest"]!.GetValue<string>()));
        Assert.Equal("duplicate", contracts.ValidateOutcome(request.ToJsonString(), raw, 1,
            request["checksum"]!["digest"]!.GetValue<string>(), raw));
    }

    [Fact]
    public async Task GeneralRequestStillRejectsMissingRequiredArchiveAndCorruptInput()
    {
        UseGeneralProfile();
        engine.Result = new("text", null);
        using var failed = JsonDocument.Parse(await Run());
        Assert.Equal("OCR_INVALID_OUTPUT", failed.RootElement.GetProperty("payload").GetProperty("safe_code").GetString());
        artifacts.Input = "changed input"u8.ToArray();
        await Assert.ThrowsAsync<ContractException>(() => Run());
        Assert.Equal(1, engine.Executions);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfiguredExecutionProfileCannotReinterpretFrozenOrGeneralRequests(bool generalRequest)
    {
        if (generalRequest) UseGeneralProfile();
        using var failed = JsonDocument.Parse(await new OcrJobProcessor(contracts, artifacts, engine,
            new EngineOptions { Profile = generalRequest ? OcrExecutionProfile.I7Synthetic : OcrExecutionProfile.General })
            .ProcessAsync(request.ToJsonString(), eventId, "svc-processing", "svc-producer"));
        Assert.Equal("OCR_UNSUPPORTED_PROFILE", failed.RootElement.GetProperty("payload").GetProperty("safe_code").GetString());
        Assert.Equal(0, engine.Executions);
        Assert.Empty(artifacts.Calls);
    }

    [Fact]
    public async Task OversizedGeneralRequestReturnsControlledFailureBeforeStorageOrEngineExecution()
    {
        UseGeneralProfile();
        using var failed = JsonDocument.Parse(await new OcrJobProcessor(contracts, artifacts, engine,
            new EngineOptions { Profile = OcrExecutionProfile.General, MaximumInputBytes = artifacts.Input.Length - 1 })
            .ProcessAsync(request.ToJsonString(), eventId, "svc-processing", "svc-producer"));
        Assert.Equal("OCR_INVALID_INPUT", failed.RootElement.GetProperty("payload").GetProperty("safe_code").GetString());
        Assert.Empty(artifacts.Calls);
        Assert.Equal(0, engine.Executions);
    }

    [Fact]
    public async Task GeneralCancellationRetainsCallerSemanticsAndDoesNotPublishOutputs()
    {
        UseGeneralProfile();
        using var cancellation = new CancellationTokenSource();
        engine.OnRun = cancellation.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(cancellation.Token));
        Assert.Empty(artifacts.Outputs);
    }

    [Fact]
    public async Task GeneralRetainedDeadlineExpiresWithoutExecutingTheEngine()
    {
        UseGeneralProfile();
        using var failed = JsonDocument.Parse(await new OcrJobProcessor(contracts, artifacts, engine)
            .ProcessAsync(request.ToJsonString(), eventId, "svc-processing", "svc-producer",
                executionDeadline: DateTimeOffset.UtcNow.AddSeconds(-1)));
        Assert.Equal("OCR_DEADLINE_EXCEEDED", failed.RootElement.GetProperty("payload").GetProperty("safe_code").GetString());
        Assert.Empty(artifacts.Calls);
    }

    [Theory]
    [InlineData("compare", "recognized text")]
    [InlineData("authoritative", "")]
    [InlineData("compare", "\u00e9\ud83d\ude00\ntext")]
    public async Task Checked_input_options_and_correlation_reach_contract_valid_artifact_outcome(string purpose, string text)
    {
        request["purpose"] = purpose;
        request["snapshot"]!["effective_options"]!["rotate_threshold"] = 17.5;
        SnapshotChanged();
        engine.Result = new(text, "%PDF-1.7\nworking\n%%EOF"u8.ToArray());
        var raw = await Run();
        Assert.Equal("new", contracts.ValidateOutcome(request.ToJsonString(), raw, 1,
            request["checksum"]!["digest"]!.GetValue<string>()));
        using var outcome = JsonDocument.Parse(raw);
        var value = outcome.RootElement;
        Assert.Equal(eventId.ToString(), value.GetProperty("event_id").GetString());
        Assert.Equal("OcrCompleted", value.GetProperty("event_type").GetString());
        Assert.Equal("ocr", value.GetProperty("payload").GetProperty("processor_kind").GetString());
        Assert.Equal(artifacts.Input, engine.Input);
        Assert.Equal("application/pdf", engine.MimeType);
        Assert.Equal(new OcrOptions(Mode: OcrMode.Force, RotateThreshold: 17.5), engine.Options);
        Assert.Equal(Encoding.UTF8.GetBytes(text), artifacts.Outputs.Single(o => o.Role == "text").Content);
        Assert.Equal(engine.Result.Archive, artifacts.Outputs.Single(o => o.Role == "working_archive").Content);
        Assert.Equal(["read:svc-processing", "write:working_archive:svc-producer", "write:text:svc-producer"], artifacts.Calls);
        Assert.Equal("artifact", value.GetProperty("payload").GetProperty("text").GetProperty("representation").GetString());
    }

    [Fact]
    public async Task Large_text_remains_outside_the_bounded_event()
    {
        engine.Result = new(new string('\u754c', 70_000), engine.Result.Archive);
        var raw = await Run();
        Assert.True(Encoding.UTF8.GetByteCount(raw) < 65_536);
        Assert.Equal(210_000, artifacts.Outputs.Single(o => o.Role == "text").Content.Length);
    }

    [Theory]
    [InlineData("engine", "ENGINE_BINDING")]
    [InlineData("profile", "PROFILE_BINDING")]
    [InlineData("options", "OPTIONS_BINDING")]
    [InlineData("input", "INPUT_BINDING")]
    [InlineData("target", "TARGET_BINDING")]
    [InlineData("unknown-option", "SCHEMA_INVALID")]
    [InlineData("outcome", "OUTCOME_TYPE")]
    public async Task Invalid_requests_never_read_storage_or_execute(string change, string expected)
    {
        switch (change)
        {
            case "engine": request["snapshot"]!["engine_manifest"]!["digest"] = new string('b', 64); break;
            case "profile": request["snapshot"]!["profile"]!["semantic_digest"] = new string('b', 64); break;
            case "options": request["options_digest"] = new string('b', 64); break;
            case "input": request["checksum"]!["digest"] = new string('b', 64); break;
            case "target": request["target"]!["document_version"] = "row:2:index:root"; break;
            case "unknown-option": request["snapshot"]!["effective_options"]!["extra"] = true; break;
            case "outcome":
                request["event_type"] = "OcrFailed";
                request["producer"] = "ocr-service";
                request["causation_id"] = Guid.NewGuid().ToString();
                request["payload"] = JsonSerializer.SerializeToNode(new
                    { disposition = "processing_failed", category = "invalid_input", safe_code = "OCR_INVALID_INPUT", retryable = false });
                break;
        }
        var error = await Assert.ThrowsAsync<ContractException>(() => Run());
        Assert.Equal(expected, error.Code);
        Assert.Empty(artifacts.Calls);
        Assert.Equal(0, engine.Executions);
    }

    [Theory]
    [InlineData("invalid_input", "OCR_INVALID_INPUT", false)]
    [InlineData("unsupported_profile", "OCR_UNSUPPORTED_PROFILE", false)]
    [InlineData("deadline_exceeded", "OCR_DEADLINE_EXCEEDED", false)]
    [InlineData("processing_failed", "OCR_ENGINE_UNAVAILABLE", true)]
    [InlineData("processing_failed", "OCR_ENGINE_FAILED", false)]
    [InlineData("processing_failed", "OCR_INVALID_OUTPUT", false)]
    [InlineData("internal_failure", "OCR_INTERNAL_ERROR", false)]
    public async Task Existing_engine_failure_classification_is_preserved_without_reexecution(string category, string code, bool retryable)
    {
        engine.Failure = new OcrProcessingException(category, code, retryable, new Exception("private path and stderr"));
        var raw = await Run();
        using var outcome = JsonDocument.Parse(raw);
        Assert.Equal("OcrFailed", outcome.RootElement.GetProperty("event_type").GetString());
        var payload = outcome.RootElement.GetProperty("payload");
        Assert.Equal(category, payload.GetProperty("category").GetString());
        Assert.Equal(code, payload.GetProperty("safe_code").GetString());
        Assert.Equal(retryable, payload.GetProperty("retryable").GetBoolean());
        Assert.DoesNotContain("private", raw);
        Assert.Empty(artifacts.Outputs);
        Assert.Equal(1, engine.Executions);
        Assert.Equal("new", contracts.ValidateOutcome(request.ToJsonString(), raw, 1,
            request["checksum"]!["digest"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData("input")]
    [InlineData("archive")]
    [InlineData("text")]
    public async Task Corrupt_artifact_bytes_or_returned_descriptors_cannot_become_success(string stage)
    {
        if (stage == "input") artifacts.Input = [9];
        else artifacts.CorruptRole = stage == "archive" ? "working_archive" : "text";
        Assert.Equal("ARTIFACT_INTEGRITY", (await Assert.ThrowsAsync<ContractException>(() => Run())).Code);
        if (stage == "input") Assert.Equal(0, engine.Executions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Artifact_failures_propagate_for_durable_caller_disposition(bool retryable)
    {
        artifacts.Failure = new ArtifactException(retryable ? "ARTIFACT_STORAGE_UNAVAILABLE" : "HOLD_REQUIRED", retryable);
        Assert.Same(artifacts.Failure, await Assert.ThrowsAsync<ArtifactException>(() => Run()));
        Assert.Equal(0, engine.Executions);
        Assert.Empty(artifacts.Outputs);
    }

    [Fact]
    public async Task Cancellation_during_engine_propagates_without_terminal_or_output()
    {
        using var cancelled = new CancellationTokenSource();
        engine.OnRun = () => cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(cancelled.Token));
        Assert.True(engine.Token.IsCancellationRequested);
        Assert.Empty(artifacts.Outputs);
    }

    [Fact]
    public async Task Precancelled_request_performs_no_IO()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(new CancellationToken(true)));
        Assert.Empty(artifacts.Calls);
        Assert.Equal(0, engine.Executions);
    }

    [Fact]
    public async Task Request_deadline_cancels_execution_and_preserves_approved_timeout_failure()
    {
        request["payload"]!["deadline_seconds"] = 1;
        engine.WaitForCancellation = true;
        using var outcome = JsonDocument.Parse(await Run().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("OcrFailed", outcome.RootElement.GetProperty("event_type").GetString());
        var payload = outcome.RootElement.GetProperty("payload");
        Assert.Equal("deadline_exceeded", payload.GetProperty("category").GetString());
        Assert.Equal("OCR_DEADLINE_EXCEEDED", payload.GetProperty("safe_code").GetString());
        Assert.False(payload.GetProperty("retryable").GetBoolean());
        Assert.True(engine.Token.IsCancellationRequested);
        Assert.Empty(artifacts.Outputs);
        Assert.Equal(1, engine.Executions);
    }

    [Fact]
    public async Task Retained_deadline_cannot_extend_the_canonical_request_budget()
    {
        request["payload"]!["deadline_seconds"] = 1;
        engine.WaitForCancellation = true;
        var processor = new OcrJobProcessor(contracts, artifacts, engine);
        using var outcome = JsonDocument.Parse(await processor.ProcessAsync(request.ToJsonString(), eventId,
            "svc-processing", "svc-producer", executionDeadline: DateTimeOffset.UtcNow.AddHours(1))
            .WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("OCR_DEADLINE_EXCEEDED", outcome.RootElement.GetProperty("payload").GetProperty("safe_code").GetString());
        Assert.Empty(artifacts.Outputs);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Invalid_engine_outputs_produce_only_the_approved_invalid_output_failure(int invalid)
    {
        engine.Result = invalid switch
        {
            0 => new("text", null), 1 => new("text", []), 2 => new("nul\0text", [1]),
            3 => new("\ud800", [1]), _ => new(null!, [1])
        };
        using var outcome = JsonDocument.Parse(await Run());
        Assert.Equal("OCR_INVALID_OUTPUT", outcome.RootElement.GetProperty("payload").GetProperty("safe_code").GetString());
        Assert.Empty(artifacts.Outputs);
    }

    [Fact]
    public async Task Unexpected_fault_is_not_hidden_as_a_terminal_receipt()
    {
        engine.Failure = new IOException("private implementation fault");
        Assert.Same(engine.Failure, await Assert.ThrowsAsync<IOException>(() => Run()));
        Assert.Empty(artifacts.Outputs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Outcome_identity_cannot_be_empty_or_alias_request_event(bool empty)
    {
        var error = await Assert.ThrowsAsync<ContractException>(() => new OcrJobProcessor(contracts, artifacts, engine)
            .ProcessAsync(request.ToJsonString(), empty ? Guid.Empty : Guid.Parse(request["event_id"]!.GetValue<string>()), "read", "write"));
        Assert.Equal("CAUSATION_BINDING", error.Code);
        Assert.Empty(artifacts.Calls);
    }

    private sealed class RecordingProcessor : IOcrProcessor
    {
        public OcrResult Result = new("recognized", "%PDF-1.7\nworking\n%%EOF"u8.ToArray());
        public Exception? Failure;
        public Action? OnRun;
        public bool WaitForCancellation;
        public int Executions;
        public byte[]? Input;
        public string? MimeType;
        public OcrOptions? Options;
        public CancellationToken Token;
        public async Task<OcrResult> ProcessAsync(byte[] input, string mimeType, OcrOptions? options, CancellationToken cancellationToken)
        {
            Executions++;
            Input = input;
            MimeType = mimeType;
            Options = options;
            Token = cancellationToken;
            OnRun?.Invoke();
            if (WaitForCancellation) await Task.Delay(Timeout.Infinite, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (Failure is not null) throw Failure;
            return Result;
        }
    }

    private sealed class RecordingArtifacts : IArtifactStore
    {
        public byte[] Input = "%PDF synthetic unit fixture"u8.ToArray();
        public string? CorruptRole;
        public ArtifactException? Failure;
        public List<string> Calls = [];
        public List<(string Role, byte[] Content)> Outputs = [];
        public Task AcquireHoldAsync(Guid requestId, string holderId, ArtifactHoldRole role, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Caller owns holds, leases and durable admission.");
        public Task ReleaseHoldAsync(Guid requestId, string holderId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No release before durable terminal commit.");
        public Task<byte[]> ReadInputAsync(Guid requestId, JsonElement inputArtifact, string holderId, CancellationToken cancellationToken)
        {
            Calls.Add("read:" + holderId);
            return Failure is null ? Task.FromResult(Input) : Task.FromException<byte[]>(Failure);
        }
        public Task<JsonElement> WriteOutputAsync(Guid requestId, string role, ReadOnlyMemory<byte> content, string holderId,
            CancellationToken cancellationToken)
        {
            Calls.Add($"write:{role}:{holderId}");
            Outputs.Add((role, content.ToArray()));
            return Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                artifact_id = Guid.NewGuid().ToString(), role,
                media_type = role == "text" ? "text/plain" : "application/pdf", byte_length = content.Length,
                digest = CorruptRole == role ? new string('0', 64) : Convert.ToHexStringLower(SHA256.HashData(content.Span))
            }));
        }
    }
}
