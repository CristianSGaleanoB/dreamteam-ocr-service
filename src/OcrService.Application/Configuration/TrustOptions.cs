namespace OcrService.Application.Configuration;

/// <summary>G3 event-origin authenticity (Critical-review draft). Disabled by default; when enabled every
/// request must be signed by the ACL and every published outcome is signed by this service.</summary>
public sealed class TrustOptions
{
    /// <summary>Whether this optional integration capability is registered or admitted.</summary>
    public bool Enabled { get; set; }
    /// <summary>Trust environment bound into the signed-event policy.</summary>
    public string Environment { get; set; } = "";
    /// <summary>Path to the digest-pinned event trust registry.</summary>
    public string RegistryPath { get; set; } = "";
    /// <summary>Expected SHA-256 identity of the event trust registry.</summary>
    public string RegistrySha256 { get; set; } = "";
    /// <summary>Path to the private outcome-signing key; never the key material.</summary>
    public string SigningKeyPath { get; set; } = "";
    /// <summary>Registry identifier for the service outcome-signing key.</summary>
    public string KeyId { get; set; } = "";

    /// <summary>Checks the configured paths, identities and finite limits required by this options boundary without contacting external services.</summary>
    /// <returns>True when the documented configuration constraints hold without external service qualification.</returns>
    public bool IsValid() =>
        !string.IsNullOrWhiteSpace(Environment) && !string.IsNullOrWhiteSpace(KeyId) &&
        Path.IsPathFullyQualified(RegistryPath) && Path.IsPathFullyQualified(SigningKeyPath) &&
        System.Text.RegularExpressions.Regex.IsMatch(RegistrySha256, "\\A[a-f0-9]{64}\\z");
}
