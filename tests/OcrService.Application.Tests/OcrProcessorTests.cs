using OcrService.Application.Engines;
using PaperlessAcl.Contracts;

namespace OcrService.Application.Tests;

public class OcrProcessorTests
{
    private static EventContracts Contracts() => new(Path.Combine(AppContext.BaseDirectory, "catalog"));

    [Fact]
    public async Task G5OptionsAndCancellationReachTheEngineAndResultIsPreserved()
    {
        using var cancellation = new CancellationTokenSource();
        var input = new byte[] { 1, 2, 3 };
        var options = new OcrOptions(Mode: OcrMode.Force);
        var result = new OcrResult("recognized", [1, 2]);
        var engine = new RecordingEngine(result);
        var actual = await new OcrProcessor(engine, Contracts()).ProcessAsync(input, "application/pdf", options, cancellation.Token);
        Assert.Same(result, actual);
        Assert.Same(input, engine.Input);
        Assert.Same(options, engine.Options);
        Assert.Equal(cancellation.Token, engine.Token);
    }

    [Fact]
    public async Task UnsupportedOptionsNeverCallTheEngine()
    {
        OcrOptions[] invalid = [new(), new(Mode: OcrMode.Redo), new(Mode: OcrMode.Force, Pages: 1),
            new(Mode: OcrMode.Force, ProduceArchive: false), new(Mode: OcrMode.Force, Language: "spa"),
            new(Mode: OcrMode.Force, OutputType: "pdfa"), new(Mode: OcrMode.Force, Clean: OcrClean.Clean),
            new(Mode: OcrMode.Force, Deskew: true), new(Mode: OcrMode.Force, Rotate: true),
            new(Mode: OcrMode.Force, RotateThreshold: 0), new(Mode: OcrMode.Force, ImageDpi: 300),
            new(Mode: OcrMode.Force, RotateThreshold: double.NaN), new(Mode: OcrMode.Force, RotateThreshold: double.PositiveInfinity),
            new(Mode: OcrMode.Force, MaxImagePixels: 0), new(Mode: OcrMode.Force, ColorConversionStrategy: "CMYK"),
            new(Mode: OcrMode.Force, MaxImagePixels: double.NaN),
            new(Mode: (OcrMode)99), new(Mode: OcrMode.Force, Clean: (OcrClean)99)];
        foreach (var options in invalid)
        {
            var engine = new RecordingEngine(new("", [1]));
            var error = await Assert.ThrowsAsync<OcrProcessingException>(() => new OcrProcessor(engine, Contracts())
                .ProcessAsync([1], "application/pdf", options));
            Assert.Equal("unsupported_profile", error.Category);
            Assert.Equal("OCR_UNSUPPORTED_PROFILE", error.SafeCode);
            Assert.False(error.Retryable);
            Assert.Null(engine.Input);
        }
    }

    [Fact]
    public async Task UnsupportedMimeAndInvalidSizeNeverReachTheEngine()
    {
        var engine = new RecordingEngine(new("", [1]));
        var processor = new OcrProcessor(engine, Contracts());
        var unsupported = await Assert.ThrowsAsync<OcrProcessingException>(() => processor.ProcessAsync([1], "image/png", new(Mode: OcrMode.Force)));
        Assert.Equal("OCR_UNSUPPORTED_PROFILE", unsupported.SafeCode);
        foreach (var bytes in new[] { Array.Empty<byte>(), new byte[10 * 1024 * 1024 + 1] })
        {
            var invalid = await Assert.ThrowsAsync<OcrProcessingException>(() => processor.ProcessAsync(bytes, "application/pdf", new(Mode: OcrMode.Force)));
            Assert.Equal("invalid_input", invalid.Category);
            Assert.Equal("OCR_INVALID_INPUT", invalid.SafeCode);
        }
        Assert.Null(engine.Input);
    }

    [Fact]
    public async Task AlreadyCancelledNeverReachesTheEngine()
    {
        var engine = new RecordingEngine(new("", [1]));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new OcrProcessor(engine, Contracts())
            .ProcessAsync([1], "application/pdf", new(Mode: OcrMode.Force), new CancellationToken(true)));
        Assert.Null(engine.Input);
    }

    [Fact]
    public async Task EngineFailureIsNotInventedAsSuccess()
    {
        var failure = new OcrProcessingException("processing_failed", "OCR_ENGINE_FAILED", false);
        var engine = new RecordingEngine(new("", [1]), failure);
        var error = await Assert.ThrowsAsync<OcrProcessingException>(() => new OcrProcessor(engine, Contracts())
            .ProcessAsync([1], "application/pdf", new(Mode: OcrMode.Force)));
        Assert.Same(failure, error);
    }

    [Fact]
    public async Task MissingRequiredResultOrNulTextIsInvalidOutput()
    {
        OcrResult[] results = [new(null!, [1]), new("text", null), new("text", []), new("nul\0text", [1])];
        foreach (var result in results)
        {
            var error = await Assert.ThrowsAsync<OcrProcessingException>(() => new OcrProcessor(new RecordingEngine(result), Contracts())
                .ProcessAsync([1], "application/pdf", new(Mode: OcrMode.Force)));
            Assert.Equal("OCR_INVALID_OUTPUT", error.SafeCode);
            Assert.False(error.Retryable);
        }
    }

    private sealed class RecordingEngine(OcrResult result, Exception? failure = null) : IOcrEngine
    {
        public byte[]? Input { get; private set; }
        public OcrOptions? Options { get; private set; }
        public CancellationToken Token { get; private set; }

        public Task<OcrResult> ProcessAsync(byte[] input, OcrOptions options, CancellationToken cancellationToken)
        {
            Input = input;
            Options = options;
            Token = cancellationToken;
            return failure is null ? Task.FromResult(result) : Task.FromException<OcrResult>(failure);
        }
    }
}
