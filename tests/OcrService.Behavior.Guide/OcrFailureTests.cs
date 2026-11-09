using OcrService.Application.Engines;

namespace OcrService.Behavior.Guide;

// OCR-35 and OCR-36: failures not covered by the OCR-04/05 image cases.
public class OcrFailureTests
{
    [Fact]
    public async Task Ocr35_PdfRenderingFailureDoesNotReturnSuccessfulResult()
    {
        // Paperless: test_gs_rendering_error_raises_parse_error (Ghostscript PDF/A rendering fails).
        var input = await Fixtures.ReadAsync("simple-digital.pdf", "1093cf6e32adbd16b06969df09215d42c4a3a8938cc18b39455953f08d1ff2ab");
        var engineFailure = new InvalidOperationException("Ghostscript PDF/A rendering failed");

        // Proposed injection point only, shared with OCR-05.
        Func<byte[], string, Task<OcrResult>> failingEngine = (_, _) => Task.FromException<OcrResult>(engineFailure);
        IOcrProcessor processor = GuideComposition.Create(failingEngine);

        var error = await Assert.ThrowsAnyAsync<Exception>(() => processor.ProcessAsync(input, "application/pdf"));

        Assert.IsNotType<OcrInvalidInputException>(error);
        Assert.True(ReferenceEquals(error, engineFailure) || ReferenceEquals(error.InnerException, engineFailure),
            "Expected the engine failure or its direct cause to be preserved.");
    }

    [Theory]
    [InlineData("text/plain")]
    [InlineData("application/msword")]
    public async Task Ocr36_UnsupportedMediaTypeIsRejectedBeforeProcessing(string mimeType)
    {
        // Paperless: test_score returns no score for these types, so the parser is never selected.
        var input = await Fixtures.ReadAsync("simple.png", "c435cd5f9adf306655bd2da3b696393291bbc939a761cf6e9513f8906caf78fd");
        var engineWasCalled = false;
        Func<byte[], string, Task<OcrResult>> engine = (_, _) =>
        {
            engineWasCalled = true;
            return Task.FromResult(new OcrResult("unexpected", null));
        };
        IOcrProcessor processor = GuideComposition.Create(engine);

        await Assert.ThrowsAsync<OcrUnsupportedMediaTypeException>(() => processor.ProcessAsync(input, mimeType));

        Assert.False(engineWasCalled, "Unsupported media types must not reach the engine.");
    }

    [Theory]
    [InlineData("application/pdf")]
    [InlineData("image/jpeg")]
    [InlineData("image/png")]
    [InlineData("image/tiff")]
    [InlineData("image/gif")]
    [InlineData("image/bmp")]
    [InlineData("image/webp")]
    [InlineData("image/heic")]
    public async Task Ocr36_SupportedMediaTypesAreNotRejectedAsUnsupported(string mimeType)
    {
        // Paperless: supported_mime_types / test_score give these eight types a score of 10.
        Func<byte[], string, Task<OcrResult>> engine = (_, _) => Task.FromResult(new OcrResult(string.Empty, null));
        IOcrProcessor processor = GuideComposition.Create(engine);

        var outcome = await Record.ExceptionAsync(() => processor.ProcessAsync([1, 2, 3], mimeType));

        Assert.IsNotType<OcrUnsupportedMediaTypeException>(outcome);
        Assert.Null(outcome);
    }
}
