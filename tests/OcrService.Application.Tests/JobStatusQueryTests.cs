using System.Text.Json;
using OcrService.Application;
using OcrService.Application.Jobs;
using PaperlessAcl.Contracts;

namespace OcrService.Application.Tests;

public sealed class JobStatusQueryTests
{
    private static readonly DateTimeOffset Created = new(2026, 11, 5, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Updated = Created.AddSeconds(3);
    private readonly EventContracts contracts = new(Path.Combine(AppContext.BaseDirectory, "catalog"));

    private JobStatusQuery Query(IJobStatusReader reader)
    {
        var catalog = Path.Combine(AppContext.BaseDirectory, "catalog");
        using var vectors = JsonDocument.Parse(File.ReadAllText(Path.Combine(catalog, "vectors/g5.v5.json")));
        return new(reader, contracts, new(new(catalog,
            vectors.RootElement.GetProperty("engine_digest").GetString()!,
            vectors.RootElement.GetProperty("multiformat_engine_digest").GetString()!)));
    }

    private OcrEvent Request()
    {
        using var vectors = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "catalog/vectors/events.v1.json")));
        return contracts.Read(vectors.RootElement[0].GetProperty("instance").GetRawText());
    }

    private static JobKey Key(OcrEvent request) => new(Guid.Parse(request.RequestId), request.AttemptGeneration);

    [Theory]
    [InlineData(JobState.Pending, DiagnosticJobState.Pending)]
    [InlineData(JobState.Leased, DiagnosticJobState.Processing)]
    public async Task OpenJobsReportStateCorrelationAndTimestampsOnly(JobState stored, DiagnosticJobState expected)
    {
        var request = Request();
        var reader = new Reader(new(Key(request), contracts.Write(request), stored, null, Created, Updated));

        var status = await Query(reader).GetAsync(Key(request).RequestId, CancellationToken.None);

        Assert.Equal(new JobStatus(Key(request).RequestId, request.AttemptGeneration, expected, request.CorrelationId,
            null, null, Created, Updated), status);
    }

    [Fact]
    public async Task SuccessfulOutcomeNeverExposesTextOrArtifactData()
    {
        var request = Request();
        var outcome = await new TransportTestProcessor(contracts, true).ProcessAsync(request, CancellationToken.None);
        var reader = new Reader(new(Key(request), contracts.Write(request), JobState.Completed, contracts.Write(outcome), Created, Updated));

        var status = await Query(reader).GetAsync(Key(request).RequestId, CancellationToken.None);

        Assert.Equal(DiagnosticJobState.Completed, status!.State);
        Assert.Null(status.FailureCategory);
        Assert.Null(status.FailureCode);
        var serialized = JsonSerializer.Serialize(status);
        Assert.DoesNotContain("synthetic transport test", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain(request.OptionsDigest, serialized, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FailedOutcomeReportsOnlyCatalogSafeCategoryAndCode()
    {
        var request = Request();
        var outcome = await new TransportTestProcessor(contracts, true, fail: true).ProcessAsync(request, CancellationToken.None);
        var reader = new Reader(new(Key(request), contracts.Write(request), JobState.Completed, contracts.Write(outcome), Created, Updated));

        var status = await Query(reader).GetAsync(Key(request).RequestId, CancellationToken.None);

        Assert.Equal(DiagnosticJobState.Failed, status!.State);
        Assert.Equal("processing_failed", status.FailureCategory);
        Assert.Equal("SYNTHETIC_FAILURE", status.FailureCode);
    }

    [Fact]
    public async Task UnknownRequestReturnsNull()
    {
        var status = await Query(new Reader(null)).GetAsync(Guid.NewGuid(), CancellationToken.None);
        Assert.Null(status);
    }

    [Fact]
    public async Task StoredRecordForAnotherRequestFailsClosed()
    {
        var request = Request();
        var reader = new Reader(new(Key(request), contracts.Write(request), JobState.Pending, null, Created, Updated));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Query(reader).GetAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task CancellationIsPropagatedToTheReader()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Query(new Reader(null)).GetAsync(Guid.NewGuid(), cancelled.Token));
    }

    [Theory]
    [InlineData("g5.v2.json", JobState.Pending, DiagnosticJobState.Pending)]
    [InlineData("g5.v2.json", JobState.Completed, DiagnosticJobState.Failed)]
    [InlineData("g5.v3.json", JobState.Leased, DiagnosticJobState.Processing)]
    [InlineData("g5.v3.json", JobState.Completed, DiagnosticJobState.Failed)]
    [InlineData("g5.v4.json", JobState.Completed, DiagnosticJobState.Failed)]
    [InlineData("g5.v5.json", JobState.Completed, DiagnosticJobState.Failed)]
    public async Task VersionedOcrJobsUseTheirPinnedValidator(string vectorFile, JobState stored, DiagnosticJobState expected)
    {
        using var vector = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "catalog/vectors", vectorFile)));
        var root = vector.RootElement;
        var request = vectorFile == "g5.v2.json"
            ? root.GetProperty("cases").EnumerateArray().Single(c => c.GetProperty("id").GetString() == "valid-request").GetProperty("raw").GetString()!
            : root.GetProperty("request").GetRawText();
        using var body = JsonDocument.Parse(request);
        var key = new JobKey(Guid.Parse(body.RootElement.GetProperty("request_id").GetString()!),
            body.RootElement.GetProperty("attempt_generation").GetInt64());
        string? outcome = null;
        if (stored == JobState.Completed)
        {
            var failed = System.Text.Json.Nodes.JsonNode.Parse(request)!;
            failed["event_type"] = "OcrFailed";
            failed["event_id"] = Guid.NewGuid().ToString();
            failed["causation_id"] = body.RootElement.GetProperty("event_id").GetString();
            failed["producer"] = "ocr-service";
            failed["payload"] = System.Text.Json.Nodes.JsonNode.Parse(
                """{"disposition":"processing_failed","category":"processing_failed","safe_code":"OCR_ENGINE_FAILED","retryable":false}""");
            outcome = failed.ToJsonString();
        }
        var status = await Query(new Reader(new(key, request, stored, outcome, Created, Updated)))
            .GetAsync(key.RequestId, CancellationToken.None);
        Assert.Equal(expected, status!.State);
        Assert.Equal(body.RootElement.GetProperty("correlation_id").GetString(), status.CorrelationId);
        Assert.DoesNotContain("payload", JsonSerializer.Serialize(status), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UnknownStoredSchemaFailsClosed()
    {
        var request = Request();
        var raw = System.Text.Json.Nodes.JsonNode.Parse(contracts.Write(request))!;
        raw["schema_id"] = "urn:sd6:ocr:unknown:v99";
        await Assert.ThrowsAsync<ContractException>(() => Query(new Reader(new(Key(request), raw.ToJsonString(),
            JobState.Pending, null, Created, Updated))).GetAsync(Key(request).RequestId, CancellationToken.None));
    }

    [Theory]
    [InlineData("g5.v2.json")]
    [InlineData("g5.v5.json")]
    public async Task OcrSuccessfulOutcomesExposeOnlyDiagnosticState(string vectorFile)
    {
        using var vector = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "catalog/vectors", vectorFile)));
        var root = vector.RootElement;
        string ReadCase(string id) => root.GetProperty("cases").EnumerateArray()
            .Single(c => c.GetProperty("id").GetString() == id).GetProperty("raw").GetString()!;
        var request = vectorFile == "g5.v2.json" ? ReadCase("valid-request") : root.GetProperty("request").GetRawText();
        var outcome = vectorFile == "g5.v2.json" ? ReadCase("valid-completed") : root.GetProperty("completed").GetRawText();
        using var body = JsonDocument.Parse(request);
        var key = new JobKey(Guid.Parse(body.RootElement.GetProperty("request_id").GetString()!),
            body.RootElement.GetProperty("attempt_generation").GetInt64());
        var status = await Query(new Reader(new(key, request, JobState.Completed, outcome, Created, Updated)))
            .GetAsync(key.RequestId, CancellationToken.None);
        Assert.Equal(DiagnosticJobState.Completed, status!.State);
        Assert.Null(status.FailureCode);
        Assert.DoesNotContain("artifact", JsonSerializer.Serialize(status), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StoredGenerationMismatchFailsClosed()
    {
        var request = Request();
        var key = Key(request) with { Generation = request.AttemptGeneration + 1 };
        await Assert.ThrowsAsync<InvalidDataException>(() => Query(new Reader(new(key, contracts.Write(request),
            JobState.Pending, null, Created, Updated))).GetAsync(key.RequestId, CancellationToken.None));
    }

    private sealed class Reader(JobStatusRecord? record) : IJobStatusReader
    {
        public Task<JobStatusRecord?> ReadLatestAsync(Guid requestId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(record);
        }
    }
}
