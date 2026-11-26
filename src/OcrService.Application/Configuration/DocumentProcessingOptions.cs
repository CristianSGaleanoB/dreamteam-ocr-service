namespace OcrService.Application.Configuration;

/// <summary>Provider-neutral document limits; callers bind these to the accepted execution policy.</summary>
public sealed record DocumentProcessingOptions
{
    public const string SectionName = "DocumentProcessing";
    public int MaximumInputBytes { get; init; }
    public int MaximumTextBytes { get; init; }
    public int MaximumPdfBytes { get; init; } = 20_971_520;
    public int MaximumPages { get; init; } = 1000;
    public long MaximumDecodedPixels { get; init; } = 100_000_000;
    public int RasterDpi { get; init; } = 300;
    public string ContractsRoot { get; init; } = "contracts";
    public string ScratchRoot { get; init; } = "/tmp/ocr-cloud";
    public string PythonExecutable { get; init; } = "/opt/document/bin/python";
    public string ProcessSessionExecutable { get; init; } = "/usr/bin/setsid";
    public string PdfValidationExecutable { get; init; } = "/usr/bin/qpdf";
    public string PdfTextExecutable { get; init; } = "/usr/bin/pdftotext";
    public string PdfRasterExecutable { get; init; } = "/usr/bin/pdftoppm";
    public string ExtractionScript { get; init; } = "/app/process_multiformat.py";
    public string ImagePreparationScript { get; init; } = "/app/prepare_multiformat.py";
    public string PdfAssemblyScript { get; init; } = "/app/cloud_pdf.py";
    public string PdfAValidatorExecutable { get; init; } = "/usr/local/bin/ocr-verapdf";
    public string TikaEndpoint { get; init; } = "";
    public string GotenbergEndpoint { get; init; } = "";
    public bool IsValid() => MaximumInputBytes > 0 && MaximumTextBytes > 0;

    public bool IsRuntimeValid() => IsValid() && MaximumPdfBytes > 0 && MaximumPages > 0 && MaximumDecodedPixels > 0 && RasterDpi is >= 10 and <= 600 &&
        new[] { PythonExecutable, ProcessSessionExecutable, PdfValidationExecutable, PdfTextExecutable,
            PdfRasterExecutable, ExtractionScript, ImagePreparationScript, PdfAssemblyScript }.All(p => Path.IsPathFullyQualified(p) && File.Exists(p)) &&
        Path.IsPathFullyQualified(ScratchRoot) && ScratchRoot != "/" &&
        new[] { TikaEndpoint, GotenbergEndpoint }.All(p => Uri.TryCreate(p, UriKind.Absolute, out var uri) &&
            uri.Scheme == "https" && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0);
}
