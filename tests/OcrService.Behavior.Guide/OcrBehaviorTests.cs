using System.Security.Cryptography;
using OcrService.Application.Engines;
using UglyToad.PdfPig;

namespace OcrService.Behavior.Guide;

// Each case invokes the real application boundary; OcrProcessor is still a skeleton.
public class OcrBehaviorTests
{
    [Fact]
    public async Task Ocr01_ImageWithTextReturnsRecognizedTextAndOnePageArchive()
    {
        var input = await Fixtures.ReadAsync("simple.png", "c435cd5f9adf306655bd2da3b696393291bbc939a761cf6e9513f8906caf78fd");
        IOcrProcessor processor = GuideComposition.Create();

        var result = await processor.ProcessAsync(input, "image/png");

        Assert.Contains("This is a test document.", result.Text);
        Assert.NotNull(result.Archive);
        using var archive = PdfDocument.Open(result.Archive);
        Assert.Equal(1, archive.NumberOfPages);
    }

    [Fact]
    public async Task Ocr02_ScannedPdfReturnsTextInPageOrderAndThreePageArchive()
    {
        var input = await Fixtures.ReadAsync("multi-page-images.pdf", "706124ecde3c31616992fa979caed17a726b1c9ccdba70e82a4ff796cea97ccf");
        IOcrProcessor processor = GuideComposition.Create();

        var result = await processor.ProcessAsync(input, "application/pdf");

        var text = result.Text.ToLowerInvariant();
        var first = text.IndexOf("page 1", StringComparison.Ordinal);
        var second = text.IndexOf("page 2", StringComparison.Ordinal);
        var third = text.IndexOf("page 3", StringComparison.Ordinal);
        Assert.True(first >= 0 && second > first && third > second, "Expected page 1, page 2, page 3 in order.");
        Assert.NotNull(result.Archive);
        using var archive = PdfDocument.Open(result.Archive);
        Assert.Equal(3, archive.NumberOfPages);
    }

    [Fact]
    public async Task Ocr03_ImageWithoutTextReturnsEmptyTextAndPdfArchive()
    {
        var input = await Fixtures.ReadAsync("no-text-alpha.png", "a0ea205979f49e4ddfb98462be55cb7c175181b90fb7da1c8a3d8614eabaf21b");
        IOcrProcessor processor = GuideComposition.Create();

        var result = await processor.ProcessAsync(input, "image/png");

        Assert.Equal(string.Empty, result.Text);
        Assert.NotNull(result.Archive);
        using var archive = PdfDocument.Open(result.Archive);
        Assert.True(archive.NumberOfPages > 0);
    }

    [Fact]
    public async Task Ocr04_CorruptImageDoesNotReturnSuccessfulResult()
    {
        IOcrProcessor processor = GuideComposition.Create();
        var input = "not a PNG image"u8.ToArray();

        // This application-level error category is proposed, not yet agreed.
        await Assert.ThrowsAsync<OcrInvalidInputException>(() => processor.ProcessAsync(input, "image/png"));
    }

    [Fact]
    public async Task Ocr05_EngineFailureDoesNotReturnSuccessfulResult()
    {
        var input = await Fixtures.ReadAsync("simple.png", "c435cd5f9adf306655bd2da3b696393291bbc939a761cf6e9513f8906caf78fd");
        var engineWasCalled = false;
        var engineFailure = new InvalidOperationException("OCR engine failed");

        // Proposed injection point only: the concrete service may use a different seam.
        Func<byte[], string, Task<OcrResult>> failingEngine = (_, _) =>
        {
            engineWasCalled = true;
            return Task.FromException<OcrResult>(engineFailure);
        };
        IOcrProcessor processor = GuideComposition.Create(failingEngine);

        var error = await Assert.ThrowsAnyAsync<Exception>(() => processor.ProcessAsync(input, "image/png"));

        Assert.True(engineWasCalled, "The processor must invoke the failing engine.");
        Assert.IsNotType<OcrInvalidInputException>(error);
        Assert.True(ReferenceEquals(error, engineFailure) || ReferenceEquals(error.InnerException, engineFailure),
            "Expected the engine failure or its direct cause to be preserved.");
    }
}
