using Microsoft.Extensions.Configuration;
using OcrService.Application.Configuration;

namespace OcrService.Infrastructure.Providers;

/// <summary>Binds provider configuration while preserving replacement semantics for explicit allowlists.</summary>
internal static class OcrProviderConfiguration
{
    /// <summary>Explicit allowlists replace defaults, including empty or null lists; the binder otherwise appends arrays.</summary>
    /// <param name="configuration">Host configuration read without changing deployment settings.</param>
    /// <returns>Bound options with explicit allowlist replacement semantics.</returns>
    public static OcrProviderOptions Bind(IConfiguration configuration)
    {
        var section = configuration.GetSection(OcrProviderOptions.SectionName);
        var options = section.Get<OcrProviderOptions>() ?? new();
        if (section.GetChildren().Any(child => string.Equals(child.Key, nameof(OcrProviderOptions.AllowedProviders), StringComparison.OrdinalIgnoreCase)))
            options.AllowedProviders = section.GetSection(nameof(OcrProviderOptions.AllowedProviders)).Get<string[]>()!;
        return options;
    }
}
