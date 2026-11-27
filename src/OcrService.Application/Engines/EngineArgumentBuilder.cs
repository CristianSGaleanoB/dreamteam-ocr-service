using OcrService.Application.Engines;

namespace OcrService.Application.Engines;

/// <summary>Maps validated OCR options to individual OCRmyPDF process arguments.</summary>
public static class EngineArgumentBuilder
{
    /// <summary>Builds bounded single-job OCRmyPDF arguments, including mode-specific switches and optional sidecar output.</summary>
    /// <remarks>Arguments are passed separately to the process runner. Page-limited processing omits the sidecar because text is subsequently extracted from the resulting PDF.</remarks>
    /// <param name="options">Saved effective recognition, image-processing and document-output options.</param>
    /// <param name="source">Private prepared input-PDF path passed as one process argument.</param>
    /// <param name="output">Private output-PDF path passed as one process argument.</param>
    /// <param name="sidecar">Private OCR text sidecar path.</param>
    /// <param name="skipTextForAuto">Whether Auto processing should preserve pages already containing text.</param>
    /// <param name="forceOcr">Whether this invocation must use force recognition semantics.</param>
    /// <returns>The ordered individual process arguments or measured utility paths required by this operation.</returns>
    public static IReadOnlyList<string> Build(
        OcrOptions options,
        string source,
        string output,
        string sidecar,
        bool skipTextForAuto = false,
        bool forceOcr = false)
    {
        var parameters = OcrEngineParameters.From(options);
        if (options.Mode == OcrMode.Off)
            return ["--skip-text", "--ocr-engine", "none", "--output-type", options.OutputType,
                "--color-conversion-strategy", options.ColorConversionStrategy, "--jobs", "1",
                "--no-progress-bar", source, output];
        var args = new List<string>();
        switch (forceOcr ? OcrMode.Force : options.Mode)
        {
            case OcrMode.Force:
                args.Add("--force-ocr");
                break;

            case OcrMode.Redo:
                args.Add("--redo-ocr");
                break;

            case OcrMode.Off:
                args.Add("--skip-text");
                break;

            case OcrMode.Auto when skipTextForAuto:
                args.Add("--skip-text");
                break;
        }
        args.Add("--language");
        args.Add(options.Language);
        args.Add("--output-type");
        args.Add(options.OutputType);
        if (options.Pages is int pages && pages > 0)
        {
            args.Add("--pages");
            args.Add($"1-{pages}");
        }
        if (options.ImageDpi is int dpi && dpi > 0)
        {
            args.Add("--image-dpi");
            args.Add(dpi.ToString());
        }
        if (parameters.Clean) args.Add("--clean");
        if (parameters.CleanFinal) args.Add("--clean-final");
        if (parameters.Deskew) args.Add("--deskew");
        if (parameters.MaxImageMegapixels is double megapixels && megapixels >= 0)
        {
            args.Add("--max-image-mpixels");
            args.Add(megapixels.ToString("G", System.Globalization.CultureInfo.InvariantCulture));
        }
        if (options.Rotate) { args.Add("--rotate-pages"); args.Add("--rotate-pages-threshold"); args.Add(options.RotateThreshold.ToString("G", System.Globalization.CultureInfo.InvariantCulture)); }
        if (!string.Equals(options.ColorConversionStrategy, "RGB", StringComparison.Ordinal))
        {
            args.Add("--color-conversion-strategy");
            args.Add(options.ColorConversionStrategy);
        }
        args.Add("--jobs");
        args.Add("1");
        args.Add("--no-progress-bar");

        if (options.Pages is not > 0)
        {
            args.Add("--sidecar");
            args.Add(sidecar);
        }

        args.Add(source);
        args.Add(output);
        return args;
    }
}
