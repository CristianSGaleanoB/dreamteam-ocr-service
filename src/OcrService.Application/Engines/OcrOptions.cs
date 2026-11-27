namespace OcrService.Application.Engines;

// These in-process values retain the accepted settings. Supported combinations are
// checked by the selected execution profile/provider rather than inferred from defaults.
/// <summary>Effective, in-process OCR options reconstructed from an accepted request snapshot.</summary>
/// <param name="Mode">Requested recognition mode.</param>
/// <param name="Pages">Optional number of leading pages selected for recognition.</param>
/// <param name="ProduceArchive">Whether an archive is requested before document-specific archive policy is evaluated.</param>
/// <param name="ImageDpi">Optional source raster DPI.</param>
/// <param name="Rotate">Whether page orientation correction is requested.</param>
/// <param name="Deskew">Whether deskew is requested.</param>
/// <param name="Clean">Requested cleaning behavior.</param>
/// <param name="MaxImagePixels">Optional image limit in pixels; adapters enforce their supported semantics.</param>
/// <param name="Language">Recognition language identifiers.</param>
/// <param name="OutputType">Requested PDF or PDF/A output type.</param>
/// <param name="RotateThreshold">Page rotation confidence threshold.</param>
/// <param name="ColorConversionStrategy">Requested output color strategy.</param>
/// <param name="Document">Optional document conversion and archive-policy options.</param>
public sealed record OcrOptions(
    OcrMode Mode = OcrMode.Auto,
    int? Pages = null,
    bool ProduceArchive = true,
    int? ImageDpi = null,
    bool Rotate = false,
    bool Deskew = false,
    OcrClean Clean = OcrClean.None,
    double? MaxImagePixels = null,
    string Language = "eng",
    string OutputType = "pdf",
    double RotateThreshold = 12,
    string ColorConversionStrategy = "RGB",
    DocumentRequestOptions? Document = null);

/// <summary>Document conversion, metadata and archive policy accompanying multiformat processing.</summary>
/// <param name="FileName">Logical source name used for format validation and conversion.</param>
/// <param name="TimeZone">Time zone applied when mapping source dates.</param>
/// <param name="MailLayout">Selected mail composition layout.</param>
/// <param name="ArchivePolicy">Document-specific archive policy.</param>
/// <param name="CorrelationId">Correlation identity propagated across component boundaries.</param>
public sealed record DocumentRequestOptions(string FileName, string TimeZone, int MailLayout, string ArchivePolicy, string? CorrelationId = null);

/// <summary>Requested text-recognition behavior, subject to each provider's supported capabilities.</summary>
public enum OcrMode
{
    /// <summary>Uses existing text where supported and recognizes pages that need OCR.</summary>
    Auto,
    /// <summary>Requests replacement of existing OCR text; unsupported cloud paths reject it.</summary>
    Redo,
    /// <summary>Requests recognition even when input already contains text.</summary>
    Force,
    /// <summary>Disables recognition while allowing supported extraction or archive processing.</summary>
    Off,
}

/// <summary>Requested image-cleaning behavior passed through the mode compatibility rules.</summary>
public enum OcrClean
{
    /// <summary>Does not request image cleaning.</summary>
    None,
    /// <summary>Cleans the recognition input without requesting cleaned final pages.</summary>
    Clean,
    /// <summary>Requests cleaned final pages; Redo maps this to recognition-only cleaning.</summary>
    CleanFinal,
}

// Engine switches derived from the options, following the legacy OCRmyPDF argument
// rules (paperless-ngx/src/paperless/parsers/tesseract.py:303-318,368-380).
/// <summary>Engine switches derived from effective options using the retained Redo compatibility rules.</summary>
/// <param name="Clean">Requested cleaning behavior.</param>
/// <param name="CleanFinal">Whether cleaning applies to final pages.</param>
/// <param name="Deskew">Whether deskew is requested.</param>
/// <param name="MaxImageMegapixels">Converted OCRmyPDF image limit in megapixels.</param>
public sealed record OcrEngineParameters(bool Clean, bool CleanFinal, bool Deskew, double? MaxImageMegapixels)
{
    /// <summary>Conversion factor from configured pixels to OCRmyPDF megapixels.</summary>
    private const double PixelsPerMegapixel = 1_000_000.0;

    /// <summary>Derives cleaning, deskew and image-limit switches, rejecting undefined mode or cleaning values.</summary>
    /// <param name="options">Saved effective recognition, image-processing and document-output options.</param>
    /// <returns>Compatible local cleaning, deskew and image-limit switches.</returns>
    public static OcrEngineParameters From(OcrOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Enum.IsDefined(options.Mode))
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.Mode, "Undefined OCR mode.");
        }

        if (!Enum.IsDefined(options.Clean))
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.Clean, "Undefined OCR clean option.");
        }

        // OCRmyPDF rejects --clean-final and --deskew together with --redo-ocr, so redo
        // downgrades clean-final to clean and drops deskew.
        var isRedo = options.Mode == OcrMode.Redo;
        var cleanFinal = options.Clean == OcrClean.CleanFinal && !isRedo;
        var clean = options.Clean == OcrClean.Clean || (options.Clean == OcrClean.CleanFinal && isRedo);

        // Zero disables the engine's pixel limit; a negative value omits the argument.
        double? maxImageMegapixels = options.MaxImagePixels >= 0
            ? options.MaxImagePixels / PixelsPerMegapixel
            : null;

        return new OcrEngineParameters(clean, cleanFinal, options.Deskew && !isRedo, maxImageMegapixels);
    }
}
