namespace OcrService.Application.Providers;

/// <summary>A validated, immutable policy identity; it does not authorize cloud data transmission.</summary>
public sealed record OcrProviderPolicy
{
    /// <summary>Canonical identity for independent local processing.</summary>
    public const string Local = "local";
    /// <summary>Canonical identity for the Azure Document Intelligence provider.</summary>
    public const string AzureDocumentIntelligence = "azure-document-intelligence";

    /// <summary>Creates an immutable binding, rejecting unknown provider identities, nonpositive revisions and malformed digests.</summary>
    /// <param name="providerId">Closed canonical provider identity.</param>
    /// <param name="revision">Positive policy revision.</param>
    /// <param name="manifestDigest">Lowercase SHA-256 policy manifest identity.</param>
    /// <param name="engineManifestDigest">Lowercase SHA-256 implementation manifest identity.</param>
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

    /// <summary>Canonical provider identity retained with the accepted request.</summary>
    public string ProviderId { get; }
    /// <summary>Positive policy revision.</summary>
    public int Revision { get; }
    /// <summary>SHA-256 identity of the accepted execution policy manifest.</summary>
    public string ManifestDigest { get; }
    /// <summary>SHA-256 identity of the measured provider implementation manifest.</summary>
    public string EngineManifestDigest { get; }

    /// <summary>Tests the closed set of supported provider identifiers.</summary>
    /// <param name="value">Candidate canonical provider identifier.</param>
    /// <returns>True only for a supported canonical provider identifier.</returns>
    internal static bool IsKnownProvider(string? value) => value is Local or AzureDocumentIntelligence;
    /// <summary>Tests the lowercase SHA-256 representation required for policy binding.</summary>
    /// <param name="value">Candidate lowercase SHA-256 policy-manifest digest.</param>
    /// <returns>True only for the required lowercase SHA-256 representation.</returns>
    private static bool IsDigest(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}

/// <summary>Current executability of a preserved provider identity.</summary>
public enum OcrProviderAvailability {
    /// <summary>The provider is enabled and allowlisted.</summary>
    Available,
    /// <summary>The preserved provider is outside the current allowlist.</summary>
    NotAllowed,
    /// <summary>The cloud provider is allowlisted but cloud execution is disabled.</summary>
    CloudDisabled }

/// <summary>Retained provider identity paired with its current availability.</summary>
/// <param name="Policy">Immutable measured provider policy.</param>
/// <param name="Availability">Current executability without changing preserved provider identity.</param>
public sealed record OcrProviderResolution(OcrProviderPolicy Policy, OcrProviderAvailability Availability)
{
    /// <summary>Whether the resolved provider can execute under current enablement and allowlist controls.</summary>
    public bool IsExecutable => Availability == OcrProviderAvailability.Available;
}
