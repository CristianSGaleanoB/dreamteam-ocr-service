namespace OcrService.Application.Engines;

/// <summary>Executes already validated G5 options and returns processing outputs without applying document state.</summary>
public interface IOcrEngine
{
    Task<OcrResult> ProcessAsync(byte[] input, OcrOptions options, CancellationToken cancellationToken);

    bool SupportsMediaType(string mediaType) => mediaType == "application/pdf";

    Task<OcrResult> ProcessAsync(OcrInput input, OcrOptions options, CancellationToken cancellationToken) =>
        input.MediaType == "application/pdf" ? ProcessAsync(input.Content, options, cancellationToken) :
            Task.FromException<OcrResult>(new OcrProcessingException("unsupported_profile", "OCR_UNSUPPORTED_PROFILE", false));
}
