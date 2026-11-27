namespace OcrService.Application.Configuration;

/// <summary>I4 shared artifact volume (owner decision D07, local/disposable scope). Disabled by default.
/// Grants are deployment-level: the service mount must not be able to write staged input.</summary>
public sealed class ArtifactStorageOptions
{
    /// <summary>Whether this optional integration capability is registered or admitted.</summary>
    public bool Enabled { get; set; }
    /// <summary>Absolute existing artifact-volume root; filesystem grants remain deployment-owned.</summary>
    public string Root { get; set; } = "";

    /// <summary>Checks the configured paths, identities and finite limits required by this options boundary without contacting external services.</summary>
    /// <returns>True when the documented configuration constraints hold without external service qualification.</returns>
    public bool IsValid()
    {
        try
        {
            return Path.IsPathFullyQualified(Root) &&
                Path.GetFullPath(Root) != Path.GetPathRoot(Root) && Directory.Exists(Root);
        }
        catch (ArgumentException) { return false; }
    }
}
