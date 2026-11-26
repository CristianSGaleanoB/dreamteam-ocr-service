using OcrService.Application.Configuration;

namespace OcrService.Application.Providers;

public sealed class OcrProviderResolver
{
    private readonly string provider;
    private readonly bool cloudEnabled;
    private readonly HashSet<string> allowedProviders;
    private readonly Dictionary<string, OcrProviderPolicy> policies = new(StringComparer.Ordinal);

    public OcrProviderResolver(OcrProviderOptions options, IEnumerable<OcrProviderPolicy> policies)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(policies);
        if (!OcrProviderPolicy.IsKnownProvider(options.Provider))
            throw new ArgumentException("Unknown configured OCR provider.", nameof(options));
        if (options.AllowedProviders is null)
            throw new ArgumentException("Missing OCR provider allowlist.", nameof(options));

        provider = options.Provider;
        cloudEnabled = options.CloudEnabled;
        allowedProviders = new(StringComparer.Ordinal);
        foreach (var allowed in options.AllowedProviders)
            if (!OcrProviderPolicy.IsKnownProvider(allowed) || !allowedProviders.Add(allowed))
                throw new ArgumentException("Invalid OCR provider allowlist.", nameof(options));

        foreach (var policy in policies)
            if (policy is null || !this.policies.TryAdd(policy.ManifestDigest, policy))
                throw new ArgumentException("Invalid or duplicate OCR policy registration.", nameof(policies));
    }

    public OcrProviderResolution ResolveNewRequest(string policyManifestDigest)
    {
        if (policyManifestDigest is null || !policies.TryGetValue(policyManifestDigest, out var policy) ||
            policy.ProviderId != provider)
            throw new InvalidOperationException("Unknown or conflicting OCR policy binding.");
        var result = ResolveAvailability(policy);
        if (!result.IsExecutable) throw new InvalidOperationException("Selected OCR provider is disabled.");
        return result;
    }

    /// <summary>Retained identity takes precedence over current defaults; disablement only affects executability.</summary>
    public OcrProviderResolution ResolveAcceptedRequest(OcrProviderPolicy acceptedBinding)
    {
        ArgumentNullException.ThrowIfNull(acceptedBinding);
        if (!policies.TryGetValue(acceptedBinding.ManifestDigest, out var registered) || registered != acceptedBinding)
            throw new InvalidOperationException("Unknown or conflicting accepted OCR policy binding.");
        return ResolveAvailability(registered);
    }

    private OcrProviderResolution ResolveAvailability(OcrProviderPolicy policy) => new(policy,
        !allowedProviders.Contains(policy.ProviderId) ? OcrProviderAvailability.NotAllowed :
        policy.ProviderId == OcrProviderPolicy.AzureDocumentIntelligence && !cloudEnabled ? OcrProviderAvailability.CloudDisabled :
        OcrProviderAvailability.Available);
}
