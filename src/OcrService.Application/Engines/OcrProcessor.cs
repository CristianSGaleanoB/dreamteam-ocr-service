using System.Text.Json;
using OcrService.Application.Configuration;
using PaperlessAcl.Contracts;

namespace OcrService.Application.Engines;

public sealed class OcrProcessor(IOcrEngine engine, EventContracts contracts, EngineOptions? engineOptions = null) : IOcrProcessor
{
    public async Task<OcrResult> ProcessAsync(byte[] input, string mimeType, OcrOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var general = engineOptions?.Profile == OcrExecutionProfile.General;
        var maximumBytes = general ? engineOptions!.MaximumInputBytes : 10 * 1024 * 1024;
        if (input is null || input.Length == 0 || input.Length > maximumBytes)
            throw new OcrProcessingException("invalid_input", "OCR_INVALID_INPUT", false);
        if (!engine.SupportsMediaType(mimeType) || (!general && mimeType != "application/pdf") || options is null ||
            !double.IsFinite(options.RotateThreshold) ||
            (options.MaxImagePixels is double pixels && !double.IsFinite(pixels)))
            throw Unsupported();

        if (general)
        {
            ValidateGeneral(options);
        }
        else
        {
            if (!options.ProduceArchive) throw Unsupported();
            var effective = JsonSerializer.SerializeToElement(new
            {
                mode = options.Mode.ToString().ToLowerInvariant(), languages = new[] { options.Language },
                output_type = options.OutputType, pages = options.Pages,
                clean = options.Clean.ToString().ToLowerInvariant(), deskew = options.Deskew,
                rotate = options.Rotate, rotate_threshold = options.RotateThreshold,
                image_dpi = options.ImageDpi, max_image_pixels = options.MaxImagePixels,
                color_conversion_strategy = options.ColorConversionStrategy, user_args = (string?)null
            });
            try { contracts.ValidateSchema(G5Contracts.SchemaId + "#/$defs/options", effective); }
            catch (ContractException error)
            {
                throw new OcrProcessingException("unsupported_profile", "OCR_UNSUPPORTED_PROFILE", false, error);
            }
        }

        var result = general
            ? await engine.ProcessAsync(new OcrInput(input, mimeType), options, cancellationToken)
            : await engine.ProcessAsync(input, options, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var requiresArchive = options.Document is not null && result.Extraction is not null
            ? DocumentExtraction.RequiresArchive(options.Document.ArchivePolicy, result.Extraction) : options.ProduceArchive;
        if (result.Text is null || result.Text.Contains('\0') ||
            (requiresArchive && (result.Archive is null || result.Archive.Length == 0)) ||
            (result.Archive is { Length: 0 }))
            throw new OcrProcessingException("processing_failed", "OCR_INVALID_OUTPUT", false);
        return result;
    }

    private static void ValidateGeneral(OcrOptions options)
    {
        if (!Enum.IsDefined(options.Mode) || !Enum.IsDefined(options.Clean) ||
            options.Pages is <= 0 || options.ImageDpi is <= 0 ||
            options.RotateThreshold <= 0 || options.RotateThreshold > 180 ||
            options.MaxImagePixels is <= 0 ||
            string.IsNullOrWhiteSpace(options.Language) || options.Language.Length > 128 ||
            !System.Text.RegularExpressions.Regex.IsMatch(options.Language, @"\A[a-zA-Z0-9_+.-]+\z") ||
            !new[] { "pdf", "pdfa", "pdfa-1", "pdfa-2", "pdfa-3" }.Contains(options.OutputType, StringComparer.OrdinalIgnoreCase) ||
            !new[] { "RGB", "CMYK", "LeaveColorUnchanged" }.Contains(options.ColorConversionStrategy, StringComparer.Ordinal))
            throw Unsupported();
    }

    private static OcrProcessingException Unsupported() =>
        new("unsupported_profile", "OCR_UNSUPPORTED_PROFILE", false);
}
