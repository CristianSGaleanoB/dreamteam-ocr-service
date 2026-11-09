namespace OcrService.Application.Configuration;

/// <summary>G3 event-origin authenticity (Critical-review draft). Disabled by default; when enabled every
/// request must be signed by the ACL and every published outcome is signed by this service.</summary>
public sealed class TrustOptions
{
    public bool Enabled { get; set; }
    public string Environment { get; set; } = "";
    public string RegistryPath { get; set; } = "";
    public string RegistrySha256 { get; set; } = "";
    public string SigningKeyPath { get; set; } = "";
    public string KeyId { get; set; } = "";

    public bool IsValid() =>
        !string.IsNullOrWhiteSpace(Environment) && !string.IsNullOrWhiteSpace(KeyId) &&
        Path.IsPathFullyQualified(RegistryPath) && Path.IsPathFullyQualified(SigningKeyPath) &&
        System.Text.RegularExpressions.Regex.IsMatch(RegistrySha256, "\\A[a-f0-9]{64}\\z");
}
