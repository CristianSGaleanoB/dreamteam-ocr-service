using System.Text.Json;
using System.Text.RegularExpressions;
using PaperlessAcl.Contracts;

namespace OcrService.Application.Configuration;

public enum OcrExecutionProfile
{
    I7Synthetic,
    General
}

public sealed class EngineOptions
{
    public OcrExecutionProfile Profile { get; set; } = OcrExecutionProfile.I7Synthetic;
    public string Executable { get; set; } = "";
    public string PdfTextExecutable { get; set; } = "";
    public string PdfValidationExecutable { get; set; } = "";
    public string TesseractExecutable { get; set; } = "";
    public string GhostscriptExecutable { get; set; } = "";
    public string ProcessSessionExecutable { get; set; } = "";
    public string LanguageDataPath { get; set; } = "";
    public string ScratchRoot { get; set; } = "";
    public string ContractsRoot { get; set; } = "";
    public string ManifestPath { get; set; } = "";
    public string ManifestSha256 { get; set; } = "";
    public double DeadlineSeconds { get; set; }
    public int MaximumConcurrency { get; set; }
    public int MaximumTextBytes { get; set; }
    public int MaximumPdfBytes { get; set; }
    public int MaximumCapturedCharacters { get; set; }
    public string[] SyntheticInputSha256s { get; set; } = [];

    public int MaximumInputBytes { get; set; } = 20971520;
    public int MaximumPages { get; set; } = 1000;
    public bool ImagePreparationEnabled { get; set; }
    public string PreparationExecutable { get; set; } = "";
    public string PreparationScript { get; set; } = "";
    public long MaximumDecodedPixels { get; set; }
    public bool MultiformatEnabled { get; set; }
    public string MultiformatManifestPath { get; set; } = "";
    public string MultiformatManifestSha256 { get; set; } = "";
    public string MultiformatPreparationScript { get; set; } = "";
    public string MultiformatExtractorScript { get; set; } = "";
    public string TikaEndpoint { get; set; } = "";
    public string GotenbergEndpoint { get; set; } = "";

    public string ExecutionConfigurationDigest => JsonCanonicalization.Digest(JsonSerializer.Serialize(new
    {
        deadline_seconds = DeadlineSeconds, maximum_concurrency = MaximumConcurrency,
        maximum_text_bytes = MaximumTextBytes, maximum_pdf_bytes = MaximumPdfBytes,
        maximum_captured_characters = MaximumCapturedCharacters, jobs = 1, omp_thread_limit = 1
    }));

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

    private static bool IsDigest(string? value) => value is not null && Regex.IsMatch(value, "\\A[a-f0-9]{64}\\z", RegexOptions.CultureInvariant);

    private static bool AuxiliaryEndpoint(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment);
}
