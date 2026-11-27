using OcrEventContracts = PaperlessAcl.Contracts.G5Contracts;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OcrService.Infrastructure.Contracts;
using PaperlessAcl.Contracts;

namespace OcrService.EventContract.Tests;

public sealed partial class CanonicalCatalogTests
{
    private const string RoundtripLedgerSha256 = "8e04a59afcb0854604edb7fab0e6959e8060a10a06756aa2989e79d5bac2d51c";

    [Fact]
    public void Dotnet_produced_bytes_are_accepted_and_match_the_cross_language_roundtrip_pin()
    {
        var catalog = CanonicalCatalog.Verify(VendoredContracts);
        var contracts = CanonicalCatalog.LoadEventContracts(VendoredContracts);
        using var ocrVectors = JsonDocument.Parse(File.ReadAllText(Path.Combine(catalog, "vectors", "g5.v2.json")));
        var ocrContracts = new OcrEventContracts(catalog, ocrVectors.RootElement.GetProperty("engine_digest").GetString()!);
        using var eventVectors = JsonDocument.Parse(File.ReadAllText(Path.Combine(catalog, "vectors", "events.v1.json")));

        var produced = new List<(string Id, string Canonical)>();
        foreach (var vector in eventVectors.RootElement.EnumerateArray().Where(vector => vector.GetProperty("valid").GetBoolean()))
        {
            var canonical = JsonCanonicalization.Canonicalize(vector.GetProperty("instance").GetRawText());
            contracts.Read(canonical);
            produced.Add((vector.GetProperty("id").GetString()!, canonical));
        }

        foreach (var vector in ocrVectors.RootElement.GetProperty("cases").EnumerateArray()
            .Where(vector => vector.GetProperty("operation").GetString() == "read" && vector.GetProperty("valid").GetBoolean()))
        {
            var canonical = ocrContracts.Read(vector.GetProperty("raw").GetString()!);
            Assert.Equal(canonical, ocrContracts.Read(canonical));
            produced.Add((vector.GetProperty("id").GetString()!, canonical));
        }

        Assert.All(produced, entry => Assert.Equal(entry.Canonical, JsonCanonicalization.Canonicalize(entry.Canonical)));
        var ledger = string.Join("\n", produced.Select(entry => entry.Id + "\t" + entry.Canonical));
        Assert.Equal(20, produced.Count);
        Assert.Equal(RoundtripLedgerSha256, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ledger))));
    }
}
