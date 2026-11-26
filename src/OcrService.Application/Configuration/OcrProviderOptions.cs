namespace OcrService.Application.Configuration;

public sealed class OcrProviderOptions
{
    public const string SectionName = "Ocr";
    public string Provider { get; set; } = "local";
    public bool CloudEnabled { get; set; }
    public string[] AllowedProviders { get; set; } = ["local"];
    public string PolicyManifestPath { get; set; } = "";
    public string PolicyManifestSha256 { get; set; } = "";
}
