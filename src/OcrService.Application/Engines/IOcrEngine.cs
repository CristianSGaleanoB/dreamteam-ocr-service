namespace OcrService.Application.Engines;

/// <summary>Executes already validated G5 options and returns processing outputs without applying document state.</summary>
public interface IOcrEngine
{
    /// <summary>Executes OCR for the supplied input and effective options without publishing or applying the result.</summary>
    /// <param name="input">Original document bytes supplied for processing.</param>
    /// <param name="options">Saved effective recognition, image-processing and document-output options.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding validated text, optional archive bytes and available extraction evidence; no canonical document is applied.</returns>
    /// <exception cref="OcrProcessingException">The input media or selected processing profile is unsupported, or engine execution fails.</exception>
    /// <exception cref="OperationCanceledException">The supplied cancellation token cancels processing.</exception>
    Task<OcrResult> ProcessAsync(byte[] input, OcrOptions options, CancellationToken cancellationToken);

    /// <summary>Reports whether this engine accepts the declared input media type.</summary>
    /// <param name="mediaType">Declared media identity used for format dispatch.</param>
    /// <returns>True when the declared media type has a composed processing route.</returns>
    bool SupportsMediaType(string mediaType) => mediaType == "application/pdf";

    /// <summary>Executes OCR for the supplied input and effective options without publishing or applying the result.</summary>
    /// <param name="input">Original document bytes and their declared media type.</param>
    /// <param name="options">Saved effective recognition, image-processing and document-output options.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding validated text, optional archive bytes and available extraction evidence; no canonical document is applied.</returns>
    /// <exception cref="OcrProcessingException">The input media or selected processing profile is unsupported, or engine execution fails.</exception>
    /// <exception cref="OperationCanceledException">The supplied cancellation token cancels processing.</exception>
    Task<OcrResult> ProcessAsync(OcrInput input, OcrOptions options, CancellationToken cancellationToken) =>
        input.MediaType == "application/pdf" ? ProcessAsync(input.Content, options, cancellationToken) :
            Task.FromException<OcrResult>(new OcrProcessingException("unsupported_profile", "OCR_UNSUPPORTED_PROFILE", false));
}
