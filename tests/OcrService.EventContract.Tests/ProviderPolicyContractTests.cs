using OcrEventContracts = PaperlessAcl.Contracts.G5Contracts;
using System.Text.Json;
using System.Text.Json.Nodes;
using OcrService.Infrastructure.Contracts;
using PaperlessAcl.Contracts;

namespace OcrService.EventContract.Tests;

public sealed class ProviderPolicyContractTests
{
    private static string Catalog => CanonicalCatalog.Verify(FindContracts());
    private static CloudExecutionBinding Binding => new(new("azure-document-intelligence", 1, new string('e', 64)), new string('d', 64));
    private static JsonObject Vector(string version = "v6") => JsonNode.Parse(File.ReadAllText(Path.Combine(Catalog, "vectors", $"g5.{version}.json")))!.AsObject();
    private static OcrEventContracts Reader(IEnumerable<CloudExecutionBinding>? bindings = null) =>
        new(Catalog, new string('a', 64), new string('c', 64), bindings ?? [Binding]);

    [Fact]
    public void CloudSchemaRequiresExplicitTrustedRegistryAndPreservesOutcomeBinding()
    {
        var vector = Vector(); var request = vector["request"]!.ToJsonString(); var outcome = vector["completed"]!.ToJsonString();
        var reader = Reader();
        Assert.Equal(JsonCanonicalization.Canonicalize(request), reader.Read(request));
        Assert.Equal("new", reader.ValidateOutcome(request, outcome, 1, vector["request"]!["checksum"]!["digest"]!.GetValue<string>()));
        Assert.Equal("duplicate", reader.ValidateOutcome(request, outcome, 1,
            vector["request"]!["checksum"]!["digest"]!.GetValue<string>(), outcome));
        using var snapshot = JsonDocument.Parse(vector["request"]!["snapshot"]!.ToJsonString());
        Assert.Equal(OcrEventContracts.CloudSchemaId, OcrEventContracts.SchemaForSnapshot(snapshot.RootElement));
        Assert.True(OcrEventContracts.IsGeneralSchema(OcrEventContracts.CloudSchemaId));
        Assert.Equal(7, OcrEventContracts.EventVersion(OcrEventContracts.CloudSchemaId));
    }

    [Fact]
    public void DefaultAndEmptyRegistryCannotEnableCloudOnExistingHosts()
    {
        var body = Vector()["request"]!.ToJsonString();
        var reader = new OcrEventContracts(Catalog, new string('a', 64), new string('c', 64));
        Assert.Equal("CLOUD_POLICY_DISABLED", Assert.Throws<ContractException>(() => reader.Read(body)).Code);
        Assert.Equal("CLOUD_POLICY_DISABLED", Assert.Throws<ContractException>(() => Reader([]).Read(body)).Code);
    }

    [Fact]
    public void FixtureOptionsDigestIncludesTheCompleteNewPolicy()
    {
        var request = Vector()["request"]!;
        Assert.Equal(JsonCanonicalization.Digest(request["snapshot"]!.ToJsonString()), request["options_digest"]!.GetValue<string>());
        var policy = request["snapshot"]!["execution_policy"]!.AsObject();
        Assert.Equal(new[] { "manifest_digest", "provider_id", "revision" }, policy.Select(p => p.Key).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("provider_id")]
    [InlineData("revision")]
    [InlineData("manifest_digest")]
    [InlineData("engine_digest")]
    public void UnknownOrConflictingBindingsRejectBeforeExecution(string field)
    {
        var request = Vector()["request"]!.DeepClone();
        if (field == "engine_digest") request["snapshot"]!["engine_manifest"]!["digest"] = new string('f', 64);
        else request["snapshot"]!["execution_policy"]![field] = field switch
        {
            "provider_id" => JsonValue.Create("local"), "revision" => JsonValue.Create(2),
            _ => JsonValue.Create(new string('f', 64))
        };
        Assert.Throws<ContractException>(() => Reader().Read(request.ToJsonString()));
    }

    [Theory]
    [InlineData("api_key")]
    [InlineData("endpoint")]
    [InlineData("operation_id")]
    [InlineData("checkpoint")]
    public void ClosedPolicyCannotCarryCredentialsProviderUrlsOrInternalCheckpoints(string field)
    {
        var request = Vector()["request"]!.DeepClone(); request["snapshot"]!["execution_policy"]![field] = "synthetic";
        Assert.Throws<ContractException>(() => Reader().Read(request.ToJsonString()));
    }

    [Fact]
    public void MissingPolicyAndWrongProfileRemainExplicitFailures()
    {
        var request = Vector()["request"]!.DeepClone();request["snapshot"]!.AsObject().Remove("execution_policy");
        Assert.Throws<ContractException>(() => Reader().Read(request.ToJsonString()));
        request = Vector()["request"]!.DeepClone();request["snapshot"]!["profile"]!["revision"] = 2;
        Assert.Throws<ContractException>(() => Reader().Read(request.ToJsonString()));
    }

    [Fact]
    public void KnownNewPolicyCannotReplaceTheAcceptedPolicyInAnOutcome()
    {
        var vector = Vector(); var outcome = vector["completed"]!.DeepClone();
        outcome["snapshot"]!["execution_policy"]!["revision"] = 2;
        outcome["snapshot"]!["execution_policy"]!["manifest_digest"] = new string('f', 64);
        outcome["options_digest"] = JsonCanonicalization.Digest(outcome["snapshot"]!.ToJsonString());
        var reader = Reader([Binding, new(new("azure-document-intelligence", 2, new string('f', 64)), Binding.EngineManifestDigest)]);
        _ = reader.Read(outcome.ToJsonString());
        Assert.Equal("RESULT_BINDING", Assert.Throws<ContractException>(() => reader.ValidateOutcome(vector["request"]!.ToJsonString(),
            outcome.ToJsonString(), 1, vector["request"]!["checksum"]!["digest"]!.GetValue<string>())).Code);
    }

    [Fact]
    public void TrustedRegistryRejectsAmbiguousMalformedOrUnrecognizedEntries()
    {
        Assert.Throws<ContractException>(() => Reader([Binding, Binding]));
        Assert.Throws<ContractException>(() => Reader([new(new("unknown", 1, Binding.Policy.ManifestDigest), Binding.EngineManifestDigest)]));
        Assert.Throws<ContractException>(() => Reader([new(new("azure-document-intelligence", 0, Binding.Policy.ManifestDigest), Binding.EngineManifestDigest)]));
        Assert.Throws<ContractException>(() => Reader([new(Binding.Policy, "bad")]));
        Assert.Throws<ContractException>(() => Reader([null!]));
    }

    [Fact]
    public void CloudCapableReaderDoesNotRewriteOrReinterpretExistingLocalIntent()
    {
        var original = Vector("v5")["request"]!.ToJsonString();
        Assert.Equal(JsonCanonicalization.Canonicalize(original), Reader().Read(original));
        Assert.Equal(new OcrEventContracts(Catalog, new string('a', 64), new string('c', 64)).Read(original), Reader().Read(original));
    }

    [Fact]
    public void CloudOnlyCatalogRequiresNoLocalManifestAndCannotAuthorizeLocalExecution()
    {
        var reader = OcrEventContracts.ForCloud(Catalog, [Binding]);
        _ = reader.Read(Vector()["request"]!.ToJsonString());
        Assert.Equal("LOCAL_POLICY_DISABLED", Assert.Throws<ContractException>(() =>
            reader.Read(Vector("v5")["request"]!.ToJsonString())).Code);
    }

    [Fact]
    public void CloudOnlyCatalogCannotStartWithoutTrustedCloudPins()
    {
        Assert.Throws<ContractException>(() => OcrEventContracts.ForCloud(Catalog, []));
        Assert.Throws<ArgumentNullException>(() => OcrEventContracts.ForCloud(Catalog, null!));
        Assert.Throws<ContractException>(() => new OcrEventContracts(Catalog, (string)null!));
    }

    private static string FindContracts()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "OcrService.sln"))) return Path.Combine(directory.FullName, "contracts");
            directory = directory.Parent;
        }
        throw new InvalidOperationException("Independent OCR contract distribution not found.");
    }
}
