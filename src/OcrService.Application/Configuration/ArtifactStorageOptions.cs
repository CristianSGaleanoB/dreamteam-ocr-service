namespace OcrService.Application.Configuration;

/// <summary>I4 shared artifact volume (owner decision D07, local/disposable scope). Disabled by default.
/// Grants are deployment-level: the service mount must not be able to write staged input.</summary>
public sealed class ArtifactStorageOptions
{
    public bool Enabled { get; set; }
    public string Root { get; set; } = "";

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
