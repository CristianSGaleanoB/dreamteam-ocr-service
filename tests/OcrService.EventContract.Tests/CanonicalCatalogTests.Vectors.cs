using OcrEventContracts = PaperlessAcl.Contracts.G5Contracts;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OcrService.Infrastructure.Contracts;
using PaperlessAcl.Contracts;

namespace OcrService.EventContract.Tests;

public sealed partial class CanonicalCatalogTests
{
    [Theory]
    [MemberData(nameof(IdentityVectors))]
    public void Loaded_catalog_accepts_and_rejects_the_canonical_identity_vectors(string id, string definition, string instance, bool valid)
    {
        var contracts = CanonicalCatalog.LoadEventContracts(VendoredContracts);
        using var document = JsonDocument.Parse(instance);

        var accepted = true;
        try { contracts.ValidateSchema(IdentitySchema() + "#/$defs/" + definition, document.RootElement); }
        catch (ContractException) { accepted = false; }

        Assert.True(accepted == valid, id);
    }

    [Theory]
    [MemberData(nameof(JcsVectors))]
    public void Canonicalization_matches_the_canonical_jcs_vectors(string id, string? raw, string? binary64, bool valid, string? canonical, string? digest)
    {
        CanonicalCatalog.Verify(VendoredContracts);

        string Canonicalize() => binary64 is null
            ? JsonCanonicalization.Canonicalize(raw!)
            : JsonCanonicalization.Number(BitConverter.Int64BitsToDouble(unchecked((long)Convert.ToUInt64(binary64, 16))));

        if (!valid)
        {
            Assert.Throws<ContractException>(Canonicalize);
            return;
        }

        var actual = Canonicalize();
        Assert.True(actual == canonical, id);
        Assert.Equal(digest, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(actual))));
    }

    [Theory]
    [MemberData(nameof(OcrVectors))]
    public void Ocr_contracts_accept_and_reject_the_canonical_g5_vectors(string id, string vector, bool valid)
    {
        var catalog = CanonicalCatalog.Verify(VendoredContracts);
        using var vectors = JsonDocument.Parse(File.ReadAllText(Path.Combine(catalog, "vectors", "g5.v2.json")));
        var contracts = new OcrEventContracts(catalog, vectors.RootElement.GetProperty("engine_digest").GetString()!);
        using var document = JsonDocument.Parse(vector);
        var value = document.RootElement;

        var accepted = true;
        try
        {
            switch (value.GetProperty("operation").GetString())
            {
                case "read":
                    contracts.Read(value.GetProperty("raw").GetString()!);
                    break;
                case "binding":
                    contracts.ValidateOutcome(value.GetProperty("request").GetString()!,
                        value.GetProperty("outcome").GetString()!, value.GetProperty("current_generation").GetInt64(),
                        value.GetProperty("current_input_digest").GetString()!,
                        value.TryGetProperty("prior_outcome", out var prior) ? prior.GetString() : null);
                    break;
                case "artifact":
                    contracts.VerifyArtifact(value.GetProperty("artifact"),
                        Convert.FromBase64String(value.GetProperty("content_base64").GetString()!));
                    break;
                default:
                    throw new InvalidOperationException("Unknown G5 vector operation: " + id);
            }
        }
        catch (ContractException) { accepted = false; }

        Assert.True(accepted == valid, id);
    }

    public static TheoryData<string, string, string, bool> IdentityVectors()
    {
        var data = new TheoryData<string, string, string, bool>();
        foreach (var vector in VectorCases("identity.v1.json"))
            data.Add(vector.GetProperty("id").GetString()!, vector.GetProperty("definition").GetString()!,
                vector.GetProperty("instance").GetRawText(), vector.GetProperty("valid").GetBoolean());
        return data;
    }

    public static TheoryData<string, string?, string?, bool, string?, string?> JcsVectors()
    {
        var data = new TheoryData<string, string?, string?, bool, string?, string?>();
        foreach (var vector in VectorCases("jcs.v1.json"))
            data.Add(vector.GetProperty("id").GetString()!, Optional(vector, "raw"), Optional(vector, "binary64"),
                vector.GetProperty("valid").GetBoolean(), Optional(vector, "canonical"), Optional(vector, "digest"));
        return data;
    }

    public static TheoryData<string, string, bool> OcrVectors()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var vector in VectorCases("g5.v2.json"))
            data.Add(vector.GetProperty("id").GetString()!, vector.GetRawText(), vector.GetProperty("valid").GetBoolean());
        return data;
    }

    private static string IdentitySchema()
    {
        using var vectors = JsonDocument.Parse(File.ReadAllText(Path.Combine(VendoredContracts, "catalog", "vectors", "identity.v1.json")));
        return vectors.RootElement.GetProperty("schema_id").GetString()!;
    }

    private static IEnumerable<JsonElement> VectorCases(string file)
    {
        using var vectors = JsonDocument.Parse(File.ReadAllText(Path.Combine(VendoredContracts, "catalog", "vectors", file)));
        return vectors.RootElement.GetProperty("cases").EnumerateArray().Select(vector => vector.Clone()).ToList();
    }

    private static string? Optional(JsonElement vector, string name) =>
        vector.TryGetProperty(name, out var value) ? value.GetString() : null;
}
