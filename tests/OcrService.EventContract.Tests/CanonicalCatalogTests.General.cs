using OcrEventContracts = PaperlessAcl.Contracts.G5Contracts;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using OcrService.Application.Jobs;
using OcrService.Infrastructure.Contracts;
using PaperlessAcl.Contracts;

namespace OcrService.EventContract.Tests;

public sealed partial class CanonicalCatalogTests
{
    private static (OcrEventContracts Contracts, JsonObject Request) GeneralContract()
    {
        var catalog = CanonicalCatalog.Verify(VendoredContracts);
        using var vector = JsonDocument.Parse(File.ReadAllText(Path.Combine(catalog, "vectors/g5.v3.json")));
        return (new(catalog, vector.RootElement.GetProperty("engine_digest").GetString()!),
            JsonNode.Parse(vector.RootElement.GetProperty("request").GetRawText())!.AsObject());
    }

    [Fact]
    public void GeneralContractIsAdditiveAndFrozenAssetsRetainTheirExactBytes()
    {
        var (contracts, request) = GeneralContract();
        Assert.Equal(contracts.Read(request.ToJsonString()), contracts.Read(contracts.Read(request.ToJsonString())));
        using var vector = JsonDocument.Parse(File.ReadAllText(Path.Combine(VendoredContracts, "catalog/vectors/g5.v3.json")));
        var bytes = Convert.FromBase64String(vector.RootElement.GetProperty("input_content_base64").GetString()!);
        using var parsed = JsonDocument.Parse(request.ToJsonString());
        contracts.VerifyArtifact(parsed.RootElement.GetProperty("payload").GetProperty("input"), bytes, OcrEventContracts.GeneralSchemaId);
        OcrEventContracts.ValidatePdfInput(bytes);
        var frozen = Path.Combine(VendoredContracts, "catalog", "g5.v2.schema.json");
        Assert.Equal("4e900dc2e76612cc7c076b2709c42d0af5e3c1b97b21a7ed3ba6c10bfcf22c64",
            Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(frozen))));
        Assert.Equal("92c80047bf827d75a0406a447627442caeb709eda8f942dd678e2e9b5cdfce38",
            Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(VendoredContracts, "catalog/profiles/raster-pdf-force-eng.v1.json")))));
        request["schema_id"] = OcrEventContracts.SchemaId;
        request["event_version"] = 2;
        Assert.Throws<ContractException>(() => contracts.Read(request.ToJsonString()));
    }

    [Theory]
    [InlineData("reprocess")]
    [InlineData("ingest")]
    public void GeneralIdentityUsesExistingDurableJobLane(string operation)
    {
        var (contracts, request) = GeneralContract();
        request["operation"] = operation;
        if (operation == "ingest")
        {
            request["purpose"] = "authoritative";
            request["target"]!["document_id"] = "intake:" + Guid.NewGuid();
            request["target"]!["document_version"] = "1";
        }
        var events = new OcrJobEventContracts(contracts);
        var identity = events.ReadRequest(request.ToJsonString());
        Assert.Equal(Guid.Parse(request["request_id"]!.GetValue<string>()), identity.Job.RequestId);
        Assert.Equal(1, identity.Job.Generation);
        var changed = request.DeepClone();
        changed["target"]!["document_version"] = "wrong-version";
        Assert.Throws<ContractException>(() => events.ReadRequest(changed.ToJsonString()));
    }

    [Theory]
    [InlineData("profile")]
    [InlineData("engine")]
    [InlineData("digest")]
    [InlineData("input")]
    [InlineData("unknown-option")]
    [InlineData("user-args")]
    [InlineData("language")]
    [InlineData("duplicate-language")]
    [InlineData("language-budget")]
    [InlineData("media")]
    public void GeneralContractRejectsUnboundOrUnsafeRequests(string change)
    {
        var (contracts, request) = GeneralContract();
        switch (change)
        {
            case "profile": request["snapshot"]!["profile"]!["semantic_digest"] = new string('b', 64); break;
            case "engine": request["snapshot"]!["engine_manifest"]!["digest"] = new string('b', 64); break;
            case "digest": request["options_digest"] = new string('b', 64); break;
            case "input": request["payload"]!["input"]!["digest"] = new string('b', 64); break;
            case "unknown-option": request["snapshot"]!["effective_options"]!["unknown"] = true; break;
            case "user-args": request["snapshot"]!["effective_options"]!["user_args"] = "--unsafe"; break;
            case "language": request["snapshot"]!["effective_options"]!["languages"] = new JsonArray("../eng"); break;
            case "duplicate-language": request["snapshot"]!["effective_options"]!["languages"] = new JsonArray("eng", "eng"); break;
            case "language-budget":
                request["snapshot"]!["effective_options"]!["languages"] = new JsonArray(Enumerable.Range(0, 16)
                    .Select(value => (JsonNode?)JsonValue.Create(new string('a', 30) + value.ToString(System.Globalization.CultureInfo.InvariantCulture))).ToArray());
                break;
            case "media": request["payload"]!["input"]!["media_type"] = "image/png"; break;
        }
        if (change != "digest") request["options_digest"] = JsonCanonicalization.Digest(request["snapshot"]!.ToJsonString());
        Assert.Throws<ContractException>(() => contracts.Read(request.ToJsonString()));
    }

    [Theory]
    [InlineData("required-archive")]
    [InlineData("unexpected-archive")]
    public void GeneralOutcomeMustHonorTheBoundArchivePolicy(string change)
    {
        var (contracts, request) = GeneralContract();
        var intent = change == "required-archive";
        request["snapshot"]!["required_outputs"]!["archive_intent"] = intent;
        request["options_digest"] = contracts.ReadSnapshot(request["snapshot"]!.ToJsonString()).OptionsDigest;
        var outcome = request.DeepClone();
        outcome["event_type"] = "OcrCompleted";
        outcome["event_id"] = Guid.NewGuid().ToString();
        outcome["causation_id"] = request["event_id"]!.DeepClone();
        outcome["producer"] = "ocr-service";
        var archive = new JsonObject { ["present"] = !intent };
        if (!intent)
            archive["artifact"] = JsonSerializer.SerializeToNode(new { artifact_id = Guid.NewGuid().ToString(),
                role = "working_archive", media_type = "application/pdf", byte_length = 1, digest = new string('a', 64) });
        outcome["payload"] = new JsonObject
        {
            ["disposition"] = "processing_succeeded", ["processor_kind"] = "ocr",
            ["text"] = new JsonObject { ["representation"] = "inline", ["value"] = "text" }, ["archive"] = archive
        };
        Assert.Equal("OUTPUT_INTENT", Assert.Throws<ContractException>(() => contracts.ValidateOutcome(
            request.ToJsonString(), outcome.ToJsonString(), 1, request["checksum"]!["digest"]!.GetValue<string>())).Code);
    }
}
