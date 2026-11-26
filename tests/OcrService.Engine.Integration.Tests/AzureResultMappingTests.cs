using System.Text;
using System.Text.Json;
using OcrService.Application.Engines;
using OcrService.Infrastructure.Engines.AzureDocumentIntelligence;

namespace OcrService.Engine.Integration.Tests;

public sealed class AzureResultMappingTests
{
    [Fact]
    public void CompleteReadMapsNormalizedTextWithoutClaimingAnyArchiveArtifact()
    {
        var result = new AzureResultMapper(4000, 1000).MapReadResult(Json("  Invoice\t 123\r\n  paid  ", [1, 2, 3]), [1, 2, 3]);
        Assert.Equal("Invoice 123\r\npaid", result.Text); Assert.Equal(new[] { 1, 2, 3 }, result.PageNumbers);
    }

    [Theory]
    [InlineData("line\0word", "line word")]
    [InlineData("  \t\r\n  ", "")]
    [InlineData("café 漢字", "café 漢字")]
    public void RecognizedUnicodeWhitespaceAndEmptyPagesPreserveExistingNormalization(string text, string expected)
    {
        var result = new AzureResultMapper(4000, 1000).MapReadResult(Json(text, [1]), [1]);
        Assert.Equal(expected, result.Text);
    }

    [Fact]
    public void FreeTierTruncationIsNotCompleteDocumentSuccess()
    {
        AssertInvalid(() => new AzureResultMapper(4000, 1000).MapReadResult(Json("first two only", [1, 2]), [1, 2, 3]));
    }

    [Fact]
    public void ExplicitPageSelectionIsCheckedAgainstThePreparedSelection()
    {
        Assert.Equal(new[] { 1, 3 }, new AzureResultMapper(4000, 1000).MapReadResult(Json("requested pages", [1, 3]), [1, 3]).PageNumbers);
        AssertInvalid(() => new AzureResultMapper(4000, 1000).MapReadResult(Json("unexpected page", [1, 2]), [1, 3]));
    }

    [Theory]
    [InlineData("running", "prebuilt-read", "2024-11-30")]
    [InlineData("failed", "prebuilt-read", "2024-11-30")]
    [InlineData("succeeded", "wrong-model", "2024-11-30")]
    [InlineData("succeeded", "prebuilt-read", "other-api")]
    public void WrongOperationEvidenceCannotBecomeSuccessfulText(string status, string model, string api)
    {
        AssertInvalid(() => new AzureResultMapper(4000, 1000).MapReadResult(Json("synthetic", [1], status, model, api), [1]));
    }

    [Fact]
    public void DuplicateMissingAndOutOfOrderPageEvidenceIsExplicitlyRejected()
    {
        var mapper = new AzureResultMapper(4000, 1000);
        AssertInvalid(() => mapper.MapReadResult(Json("duplicate", [1, 1]), [1, 2]));
        AssertInvalid(() => mapper.MapReadResult(Json("out of order", [2, 1]), [1, 2]));
        AssertInvalid(() => mapper.MapReadResult(Json("missing", []), [1]));
    }

    [Fact]
    public void TextBudgetCountsUtf8BytesAndDoesNotSilentlyTruncate()
    {
        var mapper = new AzureResultMapper(4000, 3);
        Assert.Equal("é", mapper.MapReadResult(Json("é", [1]), [1]).Text);
        AssertInvalid(() => mapper.MapReadResult(Json("éé", [1]), [1]));
        AssertInvalid(() => new AzureResultMapper(20, 1000).MapReadResult(Json("synthetic", [1]), [1]));
    }

    [Theory]
    [InlineData("invalid JSON")]
    [InlineData("{\"status\":\"succeeded\",\"analyzeResult\":{\"modelId\":\"prebuilt-read\",\"apiVersion\":\"2024-11-30\",\"content\":null,\"pages\":[{\"pageNumber\":1}]}}")]
    public void MalformedResultsExposeOnlyCompatibleSafeErrors(string json)
    {
        AssertInvalid(() => new AzureResultMapper(4000, 1000).MapReadResult(Encoding.UTF8.GetBytes(json), [1]));
    }

    [Fact]
    public void PreparationMustSupplyPositiveCompletePageEvidence()
    {
        var mapper = new AzureResultMapper(4000, 1000);
        Assert.Throws<ArgumentException>(() => mapper.MapReadResult(Json("synthetic", [1]), []));
        Assert.Throws<ArgumentException>(() => mapper.MapReadResult(Json("synthetic", [1]), [0]));
        Assert.Throws<ArgumentException>(() => mapper.MapReadResult(Json("synthetic", [1]), [1, 1]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AzureResultMapper(0, 1000));
    }

    private static byte[] Json(string text, int[] pages, string status = "succeeded", string model = "prebuilt-read", string api = "2024-11-30") =>
        JsonSerializer.SerializeToUtf8Bytes(new { status, analyzeResult = new { modelId = model, apiVersion = api, content = text,
            pages = pages.Select(p => new { pageNumber = p }).ToArray() } });
    private static void AssertInvalid(Action action)
    {
        var error = Assert.Throws<OcrProcessingException>(action); Assert.Equal("processing_failed", error.Category);
        Assert.Equal("OCR_AZURE_INVALID_RESULT", error.SafeCode); Assert.False(error.Retryable); Assert.Null(error.InnerException);
    }
}
