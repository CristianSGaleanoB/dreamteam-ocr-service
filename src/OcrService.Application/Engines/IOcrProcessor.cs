namespace OcrService.Application.Engines;

// In-process boundary for OCR behavior; this is not an event or transport schema.
public interface IOcrProcessor
{
    Task<OcrResult> ProcessAsync(byte[] input, string mimeType, OcrOptions? options = null);
}

// Archive is null when no archive is produced: it was not requested, or the
// document must not be modified (digitally signed or encrypted PDFs).
public sealed record OcrResult(string Text, byte[]? Archive);

// Provisional application-level classification; it is not a transport contract.
public sealed class OcrInvalidInputException(string message, Exception? innerException = null)
    : Exception(message, innerException);

// The media type is not one of the supported document types.
public sealed class OcrUnsupportedMediaTypeException(string message) : Exception(message);
