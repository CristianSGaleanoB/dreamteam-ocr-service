namespace OcrService.Application.Engines;

// Options mirror the Paperless OCR settings that have a baseline test. Defaults
// are provisional: only the combinations used by the baseline cases are specified.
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

public sealed record DocumentRequestOptions(string FileName, string TimeZone, int MailLayout, string ArchivePolicy, string? CorrelationId = null);

public enum OcrMode
{
    Auto,
    Redo,
    Force,
    Off,
}

public enum OcrClean
{
    None,
    Clean,
    CleanFinal,
}

// Engine switches derived from the options, following the legacy OCRmyPDF argument
// rules (paperless-ngx/src/paperless/parsers/tesseract.py:303-318,368-380).
public sealed record OcrEngineParameters(bool Clean, bool CleanFinal, bool Deskew, double? MaxImageMegapixels)
{
    private const double PixelsPerMegapixel = 1_000_000.0;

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
