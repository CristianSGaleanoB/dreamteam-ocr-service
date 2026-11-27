namespace OcrService.Application.Configuration;

/// <summary>Administrative provider defaults and optional cloud capability bindings.</summary>
public sealed class OcrProviderOptions
{
    /// <summary>Configuration section used to bind this options object.</summary>
    public const string SectionName = "Ocr";
    /// <summary>Administrative default provider; accepted request bindings retain their own provider identity.</summary>
    public string Provider { get; set; } = "local";
    /// <summary>Whether optional cloud execution is enabled alongside provider allowlisting.</summary>
    public bool CloudEnabled { get; set; }
    /// <summary>Closed provider allowlist; explicit configured entries replace defaults.</summary>
    public string[] AllowedProviders { get; set; } = ["local"];
    /// <summary>Path to the measured cloud policy manifest.</summary>
    public string PolicyManifestPath { get; set; } = "";
    /// <summary>Expected SHA-256 identity of the measured cloud policy manifest.</summary>
    public string PolicyManifestSha256 { get; set; } = "";
}
