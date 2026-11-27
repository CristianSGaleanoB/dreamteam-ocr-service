using OcrService.Application.Configuration;

namespace OcrService.Application.Providers;

/// <summary>Resolves request-bound policy identity against registered manifests and current execution controls.</summary>
public sealed class OcrProviderResolver
{
    /// <summary>Current cloud capability switch; it does not rewrite accepted provider identities.</summary>
    private readonly bool cloudEnabled;
    /// <summary>Validated closed provider allowlist with ordinal identity comparison.</summary>
    private readonly HashSet<string> allowedProviders;
    /// <summary>Registered immutable policies indexed by manifest digest.</summary>
    private readonly Dictionary<string, OcrProviderPolicy> policies = new(StringComparer.Ordinal);

    /// <summary>Validates defaults, allowlist entries and unique policy registrations without selecting a replacement for accepted work.</summary>
    /// <param name="options">Configured provider identity, cloud capability switch and provider allowlist.</param>
    /// <param name="policies">Known immutable provider policies indexed by their manifest digests.</param>
    /// <exception cref="ArgumentNullException">Required configuration or policy registrations are absent.</exception>
    /// <exception cref="ArgumentException">Configured identities, allowlist entries or policy registrations are invalid or duplicated.</exception>
    public OcrProviderResolver(OcrProviderOptions options, IEnumerable<OcrProviderPolicy> policies)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(policies);
        if (!OcrProviderPolicy.IsKnownProvider(options.Provider))
            throw new ArgumentException("Unknown configured OCR provider.", nameof(options));
        if (options.AllowedProviders is null)
            throw new ArgumentException("Missing OCR provider allowlist.", nameof(options));

        cloudEnabled = options.CloudEnabled;
        allowedProviders = new(StringComparer.Ordinal);
        foreach (var allowed in options.AllowedProviders)
            if (!OcrProviderPolicy.IsKnownProvider(allowed) || !allowedProviders.Add(allowed))
                throw new ArgumentException("Invalid OCR provider allowlist.", nameof(options));

        foreach (var policy in policies)
            if (policy is null || !this.policies.TryAdd(policy.ManifestDigest, policy))
                throw new ArgumentException("Invalid or duplicate OCR policy registration.", nameof(policies));
    }

    /// <summary>Requires a known manifest binding and an executable allowlisted provider for new admission.</summary>
    /// <param name="policyManifestDigest">Manifest digest recorded in the request snapshot.</param>
    /// <returns>The unchanged immutable policy identity paired with current executability.</returns>
    /// <exception cref="InvalidOperationException">The policy binding is unknown or its provider is not currently executable.</exception>
    public Func<string, bool, OcrProviderResolution?>? TrustedRuntimePolicy { private get; set; }

    public OcrProviderResolution ResolveNewRequest(string policyManifestDigest)
    {
        var runtime = TrustedRuntimePolicy?.Invoke(policyManifestDigest, true);
        if (runtime is not null)
        {
            if (!runtime.IsExecutable) throw new InvalidOperationException("Selected OCR provider is disabled.");
            return runtime;
        }
        if (policyManifestDigest is null || !policies.TryGetValue(policyManifestDigest, out var policy))
            throw new InvalidOperationException("Unknown or conflicting OCR policy binding.");
        var result = ResolveAvailability(policy);
        if (!result.IsExecutable) throw new InvalidOperationException("Selected OCR provider is disabled.");
        return result;
    }

    /// <summary>Retained identity takes precedence over current defaults; disablement only affects executability.</summary>
    /// <param name="acceptedBinding">Immutable provider policy retained with the admitted request.</param>
    /// <returns>The unchanged immutable policy identity paired with current executability.</returns>
    /// <exception cref="ArgumentNullException">The retained binding is absent.</exception>
    /// <exception cref="InvalidOperationException">The retained binding does not match a registered immutable policy.</exception>
    public OcrProviderResolution ResolveAcceptedRequest(OcrProviderPolicy acceptedBinding)
    {
        ArgumentNullException.ThrowIfNull(acceptedBinding);
        var runtime = TrustedRuntimePolicy?.Invoke(acceptedBinding.ManifestDigest, false);
        if (runtime is not null)
        {
            if (runtime.Policy != acceptedBinding) throw new InvalidOperationException("Conflicting accepted OCR binding.");
            return runtime;
        }
        if (!policies.TryGetValue(acceptedBinding.ManifestDigest, out var registered) || registered != acceptedBinding)
            throw new InvalidOperationException("Unknown or conflicting accepted OCR policy binding.");
        return ResolveAvailability(registered);
    }

    /// <summary>Computes current availability while preserving the supplied policy identity.</summary>
    /// <param name="policy">Immutable provider identity bound to its policy-manifest digest.</param>
    /// <returns>The unchanged immutable policy identity paired with current executability.</returns>
    private OcrProviderResolution ResolveAvailability(OcrProviderPolicy policy) => new(policy,
        !allowedProviders.Contains(policy.ProviderId) ? OcrProviderAvailability.NotAllowed :
        policy.ProviderId == OcrProviderPolicy.AzureDocumentIntelligence && !cloudEnabled ? OcrProviderAvailability.CloudDisabled :
        OcrProviderAvailability.Available);
}
