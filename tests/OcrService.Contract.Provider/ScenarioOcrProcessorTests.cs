using OcrService.Application.Engines;

namespace OcrService.Contract.Provider;

public sealed class ScenarioOcrProcessorTests
{
    [Theory]
    [InlineData("a PNG image containing text is submitted", "image/png")]
    [InlineData("a PNG image without text is submitted", "image/png")]
    [InlineData("a corrupt PNG image is submitted", "image/png")]
    [InlineData("the OCR engine fails on a valid image", "image/png")]
    [InlineData("a scanned three-page PDF is submitted", "application/pdf")]
    [InlineData("a scanned three-page PDF is submitted with options", "application/pdf")]
    [InlineData("a digitally signed PDF is submitted", "application/pdf")]
    [InlineData("a plain text document is submitted", "text/plain")]
    public async Task RejectsAndRecordsIncorrectMimeType(string state, string expectedMimeType)
    {
        var processor = new ScenarioOcrProcessor();
        processor.Use(state);
        var wrongMimeType = expectedMimeType == "image/png" ? "application/pdf" : "image/png";

        await Assert.ThrowsAsync<ProviderMimeMismatchException>(() =>
            processor.ProcessAsync("sample-document-bytes"u8.ToArray(), wrongMimeType));

        Assert.Contains(processor.MimeMismatches, mismatch =>
            mismatch.Contains(state) && mismatch.Contains(expectedMimeType) && mismatch.Contains(wrongMimeType));
    }

    [Theory]
    [InlineData("a PNG image containing text is submitted", "image/png", "This is a test document.")]
    [InlineData("a PNG image without text is submitted", "image/png", "")]
    [InlineData("a scanned three-page PDF is submitted", "application/pdf", "page 1\npage 2\npage 3")]
    [InlineData("a scanned three-page PDF is submitted with options", "application/pdf", "page 1\npage 2")]
    [InlineData("a digitally signed PDF is submitted", "application/pdf", "This is a digitally signed PDF")]
    public async Task ReturnsScenarioResultForCorrectMimeType(string state, string mimeType, string expectedText)
    {
        var processor = new ScenarioOcrProcessor();
        processor.Use(state);
        var options = state.EndsWith("with options", StringComparison.Ordinal)
            ? new OcrOptions(OcrMode.Redo, Pages: 2, ProduceArchive: true, ImageDpi: 72,
                Rotate: true, Deskew: false, Clean: OcrClean.CleanFinal, MaxImagePixels: 89478485.0)
            : null;

        var result = await processor.ProcessAsync("sample-document-bytes"u8.ToArray(), mimeType, options);

        Assert.Equal(expectedText, result.Text);
        Assert.Empty(processor.MimeMismatches);
    }

    [Theory]
    [InlineData("a corrupt PNG image is submitted", "image/png", typeof(OcrInvalidInputException))]
    [InlineData("the OCR engine fails on a valid image", "image/png", typeof(InvalidOperationException))]
    [InlineData("a plain text document is submitted", "text/plain", typeof(OcrUnsupportedMediaTypeException))]
    public async Task ReturnsScenarioErrorForCorrectMimeType(string state, string mimeType, Type expectedException)
    {
        var processor = new ScenarioOcrProcessor();
        processor.Use(state);

        await Assert.ThrowsAsync(expectedException, () =>
            processor.ProcessAsync("sample-document-bytes"u8.ToArray(), mimeType));
        Assert.Empty(processor.MimeMismatches);
    }
}
