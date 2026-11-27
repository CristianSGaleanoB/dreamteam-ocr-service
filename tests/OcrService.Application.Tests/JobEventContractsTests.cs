using System.Text.Json;
using System.Text.Json.Nodes;
using OcrService.Application.Jobs;
using PaperlessAcl.Contracts;

namespace OcrService.Application.Tests;

public sealed class JobEventContractsTests
{
    private readonly string request;
    private readonly string outcome;
    private readonly OcrJobEventContracts ocrContracts;
    private readonly SyntheticJobEventContracts synthetic = new(new(Path.Combine(AppContext.BaseDirectory, "catalog")));

    public JobEventContractsTests()
    {
        var catalog = Path.Combine(AppContext.BaseDirectory, "catalog");
        using var vectors = JsonDocument.Parse(File.ReadAllText(Path.Combine(catalog, "vectors/g5.v2.json")));
        var cases = vectors.RootElement.GetProperty("cases").EnumerateArray().ToArray();
        request = cases.Single(c => c.GetProperty("id").GetString() == "valid-request").GetProperty("raw").GetString()!;
        outcome = cases.Single(c => c.GetProperty("id").GetString() == "valid-completed").GetProperty("raw").GetString()!;
        ocrContracts = new(new(catalog, vectors.RootElement.GetProperty("engine_digest").GetString()!));
    }

    [Fact]
    public void Reads_Ocr_identity_and_validates_pair_without_changing_canonical_contract()
    {
        var admitted = ocrContracts.ReadRequest(request);
        var completed = ocrContracts.ReadOutcome(outcome);
        Assert.Equal(new JobKey(Guid.Parse("22222222-2222-4222-8222-222222222222"), 1), admitted.Job);
        Assert.Equal(admitted.Job, completed.Job);
        Assert.NotEqual(admitted.EventId, completed.EventId);
        Assert.Equal(JsonCanonicalization.Digest(request), admitted.Fingerprint);
        Assert.Equal(JsonCanonicalization.Digest(outcome), completed.Fingerprint);
        ocrContracts.ValidateBinding(request, outcome);
    }

    [Fact]
    public void Canonical_equivalent_JSON_has_one_fingerprint()
    {
        var formatted = JsonNode.Parse(request)!.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        Assert.Equal(ocrContracts.ReadRequest(request), ocrContracts.ReadRequest(formatted));
    }

    [Theory]
    [InlineData("correlation_id", "55555555-5555-4555-8555-555555555555")]
    [InlineData("request_id", "55555555-5555-4555-8555-555555555555")]
    [InlineData("purpose", "authoritative")]
    public void Rejects_unbound_outcomes(string field, string value)
    {
        var changed = JsonNode.Parse(outcome)!;
        changed[field] = value;
        Assert.Throws<ContractException>(() => ocrContracts.ValidateBinding(request, changed.ToJsonString()));
    }

    [Fact]
    public void Request_and_outcome_channels_cannot_be_interchanged()
    {
        Assert.Throws<ContractException>(() => ocrContracts.ReadOutcome(request));
        Assert.Throws<ContractException>(() => ocrContracts.ReadRequest(outcome));
    }

    [Fact]
    public void Default_synthetic_validator_never_admits_Ocr()
    {
        Assert.Throws<ContractException>(() => synthetic.ReadRequest(request));
        Assert.Throws<ContractException>(() => synthetic.ReadOutcome(outcome));
    }

    [Fact]
    public void Ocr_validator_never_admits_the_synthetic_v1_lane()
    {
        using var vectors = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "catalog/vectors/events.v1.json")));
        var raw = vectors.RootElement[0].GetProperty("instance").GetRawText();
        Assert.Throws<ContractException>(() => ocrContracts.ReadRequest(raw));
    }

    [Fact]
    public void Engine_binding_is_checked_before_durable_admission()
    {
        var changed = JsonNode.Parse(request)!;
        changed["snapshot"]!["engine_manifest"]!["digest"] = new string('b', 64);
        Assert.Equal("ENGINE_BINDING", Assert.Throws<ContractException>(() => ocrContracts.ReadRequest(changed.ToJsonString())).Code);
    }

    [Fact]
    public void Unchanged_synthetic_requests_keep_their_existing_fingerprint()
    {
        var contracts = new EventContracts(Path.Combine(AppContext.BaseDirectory, "catalog"));
        using var vectors = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "catalog/vectors/events.v1.json")));
        var raw = vectors.RootElement[0].GetProperty("instance").GetRawText();
        Assert.Equal(EventContracts.Fingerprint(contracts.Read(raw)), synthetic.ReadRequest(raw).Fingerprint);
    }

    [Fact]
    public void Oversized_Ocr_body_is_rejected_before_durable_processing()
    {
        Assert.Equal("EVENT_TOO_LARGE", Assert.Throws<ContractException>(() =>
            ocrContracts.ReadRequest(new string(' ', OcrProtocol.MaximumEventBytes) + request)).Code);
    }

    [Fact]
    public void Synthetic_admission_still_rejects_schema_valid_non_test_purpose()
    {
        var (contracts, value) = SyntheticRequest();
        Assert.Equal("SYNTHETIC_SCOPE_REQUIRED", Assert.Throws<ContractException>(() =>
            synthetic.ReadRequest(contracts.Write(value with { Purpose = OcrPurpose.Authoritative }))).Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Synthetic_outcome_guard_rejects_requests_and_non_test_outcomes(bool requestChannel)
    {
        var (contracts, value) = SyntheticRequest();
        var candidate = requestChannel ? value : (await new TransportTestProcessor(contracts, true)
            .ProcessAsync(value, CancellationToken.None)) with { Purpose = OcrPurpose.Authoritative };
        Assert.Equal("OUTBOX_BINDING", Assert.Throws<ContractException>(() => synthetic.ReadOutcome(contracts.Write(candidate))).Code);
    }

    private static (EventContracts Contracts, OcrEvent Request) SyntheticRequest()
    {
        var contracts = new EventContracts(Path.Combine(AppContext.BaseDirectory, "catalog"));
        using var vectors = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "catalog/vectors/events.v1.json")));
        return (contracts, contracts.Read(vectors.RootElement[0].GetProperty("instance").GetRawText()));
    }
}
