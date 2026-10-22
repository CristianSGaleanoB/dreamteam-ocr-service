namespace OcrService.Application.Engines;

// Skeleton so the US019 behavior guide runs RED instead of failing to compile.
// The implementation story replaces this body; nothing wires it into the API yet.
public sealed class OcrProcessor : IOcrProcessor
{
    // Provisional seam used by OCR-05 to inject an engine failure.
    private readonly Func<byte[], string, Task<OcrResult>>? _engine;

    public OcrProcessor()
    {
    }

    public OcrProcessor(Func<byte[], string, Task<OcrResult>> engine) => _engine = engine;

    public Task<OcrResult> ProcessAsync(byte[] input, string mimeType, OcrOptions? options = null) =>
        throw new NotImplementedException(
            _engine is null ? "OCR processing is not implemented." : "OCR processing with an injected engine is not implemented.");
}
