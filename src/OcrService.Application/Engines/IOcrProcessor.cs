namespace OcrService.Application.Engines;

// In-process boundary for OCR behavior; this is not an event or transport schema.
/// <summary>Validates in-process OCR inputs and delegates processing without defining an event or transport schema.</summary>

public interface IOcrProcessor
{
    /// <summary>Returns validated OCR output for the supplied bytes, media identity and required effective options.</summary>
    /// <param name="input">Original document bytes supplied for processing.</param>
    /// <param name="mimeType">Declared media type of the supplied bytes.</param>
    /// <param name="options">Effective OCR options; the local processor rejects a missing value despite the optional signature.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding validated text, optional archive bytes and available extraction evidence; no canonical document is applied.</returns>
    /// <exception cref="OcrProcessingException">Input, effective options or required output fail the selected execution profile.</exception>
    /// <exception cref="OperationCanceledException">The supplied cancellation token cancels processing.</exception>
    Task<OcrResult> ProcessAsync(byte[] input, string mimeType, OcrOptions? options = null,
        CancellationToken cancellationToken = default);
}

// Null denotes no archive from the selected route. Input eligibility and provider-specific
// signature/encryption policy are validated separately; this record grants no exception.
/// <summary>Text, optional archive bytes and document-extraction evidence returned by a processing engine.</summary>
/// <param name="Text">Recognized or extracted text.</param>
/// <param name="Archive">Optional produced PDF bytes; null denotes no archive.</param>
/// <param name="Extraction">Document extraction and metadata evidence when available.</param>

public sealed record OcrResult(string Text, byte[]? Archive, PaperlessAcl.Contracts.DocumentExtraction? Extraction = null);

// Provisional application-level classification; it is not a transport contract.
/// <summary>Represents an invalid in-process input without defining a transport failure category.</summary>
/// <param name="message">Local diagnostic message for this in-process exception.</param>
/// <param name="innerException">Underlying local exception retained as diagnostic context.</param>

public sealed class OcrInvalidInputException(string message, Exception? innerException = null)
    : Exception(message, innerException);

// The media type is not one of the supported document types.
/// <summary>Reports a media type outside the in-process processing boundary.</summary>
/// <param name="message">Local diagnostic message for this in-process exception.</param>

public sealed class OcrUnsupportedMediaTypeException(string message) : Exception(message);
/// <summary>Carries a bounded processing failure classification used to construct an OcrFailed event.</summary>
/// <param name="category">Canonical processing failure category.</param>
/// <param name="safeCode">Non-sensitive failure code suitable for the integration contract.</param>
/// <param name="retryable">Whether the classified failure permits retry under the caller's policy.</param>
/// <param name="innerException">Underlying local exception retained as diagnostic context.</param>

public sealed class OcrProcessingException(string category, string safeCode, bool retryable,
    Exception? innerException = null) : Exception(safeCode, innerException)
{
    /// <summary>Canonical processing failure category.</summary>
    public string Category { get; } = category;
    /// <summary>Non-sensitive failure code carried in the outcome.</summary>
    public string SafeCode { get; } = safeCode;
    /// <summary>Whether the classified processing failure permits retry under the caller's policy.</summary>
    public bool Retryable { get; } = retryable;
}
