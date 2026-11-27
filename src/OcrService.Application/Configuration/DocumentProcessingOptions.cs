namespace OcrService.Application.Configuration;

/// <summary>Provider-neutral document limits; callers bind these to the accepted execution policy.</summary>
public sealed record DocumentProcessingOptions
{
    /// <summary>Configuration section used to bind this options object.</summary>
    public const string SectionName = "DocumentProcessing";
    /// <summary>Maximum admitted document byte length.</summary>
    public int MaximumInputBytes { get; init; }
    /// <summary>Maximum extracted or recognized text byte length.</summary>
    public int MaximumTextBytes { get; init; }
    /// <summary>Maximum produced or retrieved PDF byte length.</summary>
    public int MaximumPdfBytes { get; init; } = 20_971_520;
    /// <summary>Maximum accepted PDF page count.</summary>
    public int MaximumPages { get; init; } = 1000;
    /// <summary>Bound on decoded raster pixels before preparation.</summary>
    public long MaximumDecodedPixels { get; init; } = 100_000_000;
    /// <summary>Resolution used by independent cloud raster preparation.</summary>
    public int RasterDpi { get; init; } = 300;
    /// <summary>Root of the verified canonical contract distribution.</summary>
    public string ContractsRoot { get; init; } = "contracts";
    /// <summary>Private temporary workspace root; request workspaces are created beneath it.</summary>
    public string ScratchRoot { get; init; } = "/tmp/ocr-cloud";
    /// <summary>Absolute interpreter path for bounded document helper processes.</summary>
    public string PythonExecutable { get; init; } = "/opt/document/bin/python";
    /// <summary>Executable that creates an isolated process session for descendant cancellation.</summary>
    public string ProcessSessionExecutable { get; init; } = "/usr/bin/setsid";
    /// <summary>Absolute PDF structural validation utility path.</summary>
    public string PdfValidationExecutable { get; init; } = "/usr/bin/qpdf";
    /// <summary>Absolute PDF text-extraction utility path.</summary>
    public string PdfTextExecutable { get; init; } = "/usr/bin/pdftotext";
    /// <summary>Absolute PDF rasterization utility path.</summary>
    public string PdfRasterExecutable { get; init; } = "/usr/bin/pdftoppm";
    /// <summary>Absolute path to the bounded multiformat extraction helper.</summary>
    public string ExtractionScript { get; init; } = "/app/process_multiformat.py";
    /// <summary>Absolute path to the multiformat image-preparation helper.</summary>
    public string ImagePreparationScript { get; init; } = "/app/prepare_multiformat.py";
    /// <summary>Absolute path to the independent cloud PDF assembly helper.</summary>
    public string PdfAssemblyScript { get; init; } = "/app/cloud_pdf.py";
    /// <summary>Absolute PDF/A validator wrapper path used during required archive qualification.</summary>
    public string PdfAValidatorExecutable { get; init; } = "/usr/local/bin/ocr-verapdf";
    /// <summary>HTTPS endpoint of the dedicated document text/metadata dependency.</summary>
    public string TikaEndpoint { get; init; } = "";
    /// <summary>HTTPS endpoint of the dedicated conversion dependency.</summary>
    public string GotenbergEndpoint { get; init; } = "";
    /// <summary>Checks the configured paths, identities and finite limits required by this options boundary without contacting external services.</summary>
    /// <returns>True when the documented configuration constraints hold without external service qualification.</returns>
    public bool IsValid() => MaximumInputBytes > 0 && MaximumTextBytes > 0;

    /// <summary>Checks required helper files, bounded document limits, scratch path and HTTPS conversion endpoints before runtime composition.</summary>
    /// <returns>True when required utility files and finite runtime/dependency settings are present.</returns>
    public bool IsRuntimeValid() => IsValid() && MaximumPdfBytes > 0 && MaximumPages > 0 && MaximumDecodedPixels > 0 && RasterDpi is >= 10 and <= 600 &&
        new[] { PythonExecutable, ProcessSessionExecutable, PdfValidationExecutable, PdfTextExecutable,
            PdfRasterExecutable, ExtractionScript, ImagePreparationScript, PdfAssemblyScript }.All(p => Path.IsPathFullyQualified(p) && File.Exists(p)) &&
        Path.IsPathFullyQualified(ScratchRoot) && ScratchRoot != "/" &&
        new[] { TikaEndpoint, GotenbergEndpoint }.All(p => Uri.TryCreate(p, UriKind.Absolute, out var uri) &&
            uri.Scheme == "https" && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0);
}
