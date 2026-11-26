namespace OcrService.Application.Providers;

/// <summary>A validated, immutable policy identity; it does not authorize cloud data transmission.</summary>
public sealed record OcrProviderPolicy
{
    public const string Local = "local";
    public const string AzureDocumentIntelligence = "azure-document-intelligence";

    public OcrProviderPolicy(string providerId, int revision, string manifestDigest, string engineManifestDigest)
    {
        if (!IsKnownProvider(providerId)) throw new ArgumentException("Unknown OCR provider.", nameof(providerId));
        if (revision <= 0) throw new ArgumentOutOfRangeException(nameof(revision));
        if (!IsDigest(manifestDigest)) throw new ArgumentException("Invalid policy digest.", nameof(manifestDigest));
        if (!IsDigest(engineManifestDigest)) throw new ArgumentException("Invalid implementation digest.", nameof(engineManifestDigest));
        ProviderId = providerId;
        Revision = revision;
        ManifestDigest = manifestDigest;
        EngineManifestDigest = engineManifestDigest;
    }

    public string ProviderId { get; }
    public int Revision { get; }
    public string ManifestDigest { get; }
    public string EngineManifestDigest { get; }

    internal static bool IsKnownProvider(string? value) => value is Local or AzureDocumentIntelligence;
    private static bool IsDigest(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}

public enum OcrProviderAvailability { Available, NotAllowed, CloudDisabled }

public sealed record OcrProviderResolution(OcrProviderPolicy Policy, OcrProviderAvailability Availability)
{
    public bool IsExecutable => Availability == OcrProviderAvailability.Available;
}
