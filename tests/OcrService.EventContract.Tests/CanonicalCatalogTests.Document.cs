using OcrEventContracts = PaperlessAcl.Contracts.G5Contracts;
using System.Text.Json;
using OcrService.Infrastructure.Contracts;
using PaperlessAcl.Contracts;

namespace OcrService.EventContract.Tests;

public sealed partial class CanonicalCatalogTests
{
    [Fact]
    public void DocumentInputVectorUsesPinnedDistributionAndPreservesExistingPdfVersion()
    {
        var catalog = CanonicalCatalog.Verify(VendoredContracts);
        using var vector = JsonDocument.Parse(File.ReadAllText(Path.Combine(catalog, "vectors/g5.v4.json")));
        var contracts = new OcrEventContracts(catalog, vector.RootElement.GetProperty("engine_digest").GetString()!);
        var request = vector.RootElement.GetProperty("request");
        var input = Convert.FromBase64String(vector.RootElement.GetProperty("input_content_base64").GetString()!);
        Assert.NotEmpty(contracts.Read(request.GetRawText()));
        contracts.VerifyArtifact(request.GetProperty("payload").GetProperty("input"), input, OcrEventContracts.DocumentSchemaId);
        contracts.ValidateInputContent(request.GetProperty("payload").GetProperty("input"), input, OcrEventContracts.DocumentSchemaId);
        Assert.Equal(new[] { "application/pdf", "image/jpeg" }, contracts.DocumentInputMediaTypes.Order().ToArray());
        using var previous = JsonDocument.Parse(File.ReadAllText(Path.Combine(catalog, "vectors/g5.v3.json")));
        Assert.NotEmpty(contracts.Read(previous.RootElement.GetProperty("request").GetRawText()));
        Assert.Throws<ContractException>(() => contracts.VerifyArtifact(request.GetProperty("payload").GetProperty("input"), input,
            OcrEventContracts.GeneralSchemaId));
    }
}
