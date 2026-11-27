using System.Text.Json;
using System.Text.RegularExpressions;
using PaperlessAcl.Contracts;

namespace OcrService.Application.Configuration;

/// <summary>Distinguishes the immutable synthetic engine profile from bounded General document processing.</summary>
public enum OcrExecutionProfile
{
    /// <summary>Frozen synthetic execution with approved fixture and option restrictions.</summary>
    I7Synthetic,
    /// <summary>Bounded General processing without synthetic fixture enrollment.</summary>
    General
}

/// <summary>Local engine paths, measured manifests, execution limits and General preparation capabilities.</summary>
public sealed class EngineOptions
{
    /// <summary>Local execution profile distinguishing frozen synthetic qualification from General processing.</summary>
    public OcrExecutionProfile Profile { get; set; } = OcrExecutionProfile.I7Synthetic;
    /// <summary>Absolute OCRmyPDF executable path.</summary>
    public string Executable { get; set; } = "";
    /// <summary>Absolute PDF text-extraction utility path.</summary>
    public string PdfTextExecutable { get; set; } = "";
    /// <summary>Absolute PDF structural validation utility path.</summary>
    public string PdfValidationExecutable { get; set; } = "";
    /// <summary>Absolute local recognition executable path used for runtime validation.</summary>
    public string TesseractExecutable { get; set; } = "";
    /// <summary>Absolute local PDF conversion executable path.</summary>
    public string GhostscriptExecutable { get; set; } = "";
    /// <summary>Executable that creates an isolated process session for descendant cancellation.</summary>
    public string ProcessSessionExecutable { get; set; } = "";
    /// <summary>Absolute directory containing verified local recognition language data.</summary>
    public string LanguageDataPath { get; set; } = "";
    /// <summary>Private temporary workspace root; request workspaces are created beneath it.</summary>
    public string ScratchRoot { get; set; } = "";
    /// <summary>Root of the verified canonical contract distribution.</summary>
    public string ContractsRoot { get; set; } = "";
    /// <summary>Path to the measured local engine manifest.</summary>
    public string ManifestPath { get; set; } = "";
    /// <summary>Expected SHA-256 identity of the accepted local engine manifest.</summary>
    public string ManifestSha256 { get; set; } = "";
    /// <summary>Local processing deadline bound, in seconds.</summary>
    public double DeadlineSeconds { get; set; }
    /// <summary>Upper bound on concurrently executing work within this component.</summary>
    public int MaximumConcurrency { get; set; }
    /// <summary>Maximum extracted or recognized text byte length.</summary>
    public int MaximumTextBytes { get; set; }
    /// <summary>Maximum produced or retrieved PDF byte length.</summary>
    public int MaximumPdfBytes { get; set; }
    /// <summary>Character bound for each redirected process stream; overflow cancels the owned process.</summary>
    public int MaximumCapturedCharacters { get; set; }
    /// <summary>Approved input digests for frozen synthetic execution; General admission does not use this cohort restriction.</summary>
    public string[] SyntheticInputSha256s { get; set; } = [];

    /// <summary>Maximum admitted document byte length.</summary>
    public int MaximumInputBytes { get; set; } = 20971520;
    /// <summary>Maximum accepted PDF page count.</summary>
    public int MaximumPages { get; set; } = 1000;
    /// <summary>Whether General raster input preparation is available.</summary>
    public bool ImagePreparationEnabled { get; set; }
    /// <summary>Absolute interpreter path for the local preparation helper.</summary>
    public string PreparationExecutable { get; set; } = "";
    /// <summary>Absolute path to the local single-image preparation helper.</summary>
    public string PreparationScript { get; set; } = "";
    /// <summary>Bound on decoded raster pixels before preparation.</summary>
    public long MaximumDecodedPixels { get; set; }
    /// <summary>Whether independent multiformat local processing is registered.</summary>
    public bool MultiformatEnabled { get; set; }
    /// <summary>Path to the measured multiformat implementation manifest.</summary>
    public string MultiformatManifestPath { get; set; } = "";
    /// <summary>Expected SHA-256 identity of that multiformat manifest.</summary>
    public string MultiformatManifestSha256 { get; set; } = "";
    /// <summary>Absolute path to the bounded multiformat raster preparation helper.</summary>
    public string MultiformatPreparationScript { get; set; } = "";
    /// <summary>Absolute path to the bounded text/mail extraction helper.</summary>
    public string MultiformatExtractorScript { get; set; } = "";
    /// <summary>HTTPS endpoint of the dedicated document text/metadata dependency.</summary>
    public string TikaEndpoint { get; set; } = "";
    /// <summary>HTTPS endpoint of the dedicated conversion dependency.</summary>
    public string GotenbergEndpoint { get; set; } = "";

    /// <summary>Canonical digest of the finite local execution limits and fixed engine parallelism.</summary>
    public string ExecutionConfigurationDigest => JsonCanonicalization.Digest(JsonSerializer.Serialize(new
    {
        deadline_seconds = DeadlineSeconds, maximum_concurrency = MaximumConcurrency,
        maximum_text_bytes = MaximumTextBytes, maximum_pdf_bytes = MaximumPdfBytes,
        maximum_captured_characters = MaximumCapturedCharacters, jobs = 1, omp_thread_limit = 1
    }));

    /// <summary>Checks the configured paths, identities and finite limits required by this options boundary without contacting external services.</summary>
    /// <returns>True when the documented configuration constraints hold without external service qualification.</returns>
    public bool IsValid()
    {
        try
        {
            return Enum.IsDefined<OcrExecutionProfile>(Profile) &&
                double.IsFinite(DeadlineSeconds) && DeadlineSeconds is > 0 and <= 1800 &&
                MaximumConcurrency is >= 1 and <= 32 && MaximumTextBytes > 0 && MaximumPdfBytes > 0 &&
                MaximumCapturedCharacters > 0 && MaximumInputBytes > 0 && MaximumPages > 0 && Path.IsPathFullyQualified(ScratchRoot) &&
                Path.GetFullPath(ScratchRoot) != Path.GetPathRoot(ScratchRoot) &&
                new[] { Executable, PdfTextExecutable, PdfValidationExecutable, TesseractExecutable,
                    GhostscriptExecutable, ProcessSessionExecutable, LanguageDataPath, ContractsRoot, ManifestPath }
                    .All(Path.IsPathFullyQualified) && IsDigest(ManifestSha256) &&
                (Profile == OcrExecutionProfile.General || (SyntheticInputSha256s is not null && SyntheticInputSha256s.All(IsDigest))) &&
                (!ImagePreparationEnabled || (Profile == OcrExecutionProfile.General && MaximumDecodedPixels > 0 &&
                    Path.IsPathFullyQualified(PreparationExecutable) && Path.IsPathFullyQualified(PreparationScript))) &&
                (!MultiformatEnabled || (Profile == OcrExecutionProfile.General && ImagePreparationEnabled &&
                    Path.IsPathFullyQualified(MultiformatManifestPath) && IsDigest(MultiformatManifestSha256) &&
                    Path.IsPathFullyQualified(MultiformatPreparationScript) && Path.IsPathFullyQualified(MultiformatExtractorScript) &&
                    AuxiliaryEndpoint(TikaEndpoint) && AuxiliaryEndpoint(GotenbergEndpoint)));
        }
        catch (ArgumentException) { return false; }
    }

    /// <summary>Recognizes the lowercase SHA-256 manifest representation.</summary>
    /// <param name="value">Candidate lowercase SHA-256 implementation or profile digest.</param>
    /// <returns>True only for the required lowercase SHA-256 representation.</returns>
    private static bool IsDigest(string? value) => value is not null && Regex.IsMatch(value, "\\A[a-f0-9]{64}\\z", RegexOptions.CultureInvariant);

    /// <summary>Requires an absolute HTTPS dependency URI without user information, query or fragment.</summary>
    /// <param name="value">Configured dedicated extraction or conversion base URL.</param>
    /// <returns>True only for an absolute HTTPS dependency endpoint without user information, query or fragment.</returns>
    private static bool AuxiliaryEndpoint(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment);
}
