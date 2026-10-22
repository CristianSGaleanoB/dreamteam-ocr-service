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
    double? MaxImagePixels = null);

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

// Engine switches derived from the options. Skeleton: the rules are specified by
// OcrEngineParametersTests and implemented in the implementation story.
public sealed record OcrEngineParameters(bool Clean, bool CleanFinal, bool Deskew, double? MaxImageMegapixels)
{
    public static OcrEngineParameters From(OcrOptions options) =>
        throw new NotImplementedException("OCR engine parameter mapping is not implemented.");
}
