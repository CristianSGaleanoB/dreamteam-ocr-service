namespace OcrService.Api;

/// <summary>Bearer validation for the diagnostics surface only (A9, 2026-11-05). A diagnostics token
/// never grants broker, artifact or document authority. Timing values have no defaults: enabling
/// diagnostics requires explicit configuration, otherwise startup fails.</summary>
public sealed class DiagnosticsAuthenticationOptions
{
    /// <summary>Configuration section containing diagnostics-only bearer validation settings.</summary>
    public const string Section = "Authentication";

    /// <summary>Expected token issuer and metadata authority.</summary>
    public string Authority { get; set; } = "";
    /// <summary>Exact audience accepted for diagnostic status reads.</summary>
    public string Audience { get; set; } = "";
    /// <summary>Exact scope token required by the protected status policy.</summary>
    public string StatusScope { get; set; } = "";
    /// <summary>Explicit lifetime-validation clock tolerance, in seconds.</summary>
    public int ClockSkewSeconds { get; set; } = -1;
    /// <summary>Bounded metadata backchannel timeout, in seconds.</summary>
    public int MetadataTimeoutSeconds { get; set; }
    /// <summary>Minimum key/metadata refresh interval, in seconds.</summary>
    public int RefreshIntervalSeconds { get; set; }
    /// <summary>Automatic key/metadata refresh interval, in seconds.</summary>
    public int AutomaticRefreshIntervalSeconds { get; set; }

    /// <summary>Permits plain-HTTP metadata only for disposable isolated test identity providers.
    /// Must never be set in deployment configuration.</summary>
    public bool AllowInsecureIsolatedAuthority { get; set; }

    /// <summary>Checks authority shape, exact audience/scope tokens and explicit finite validation timings.</summary>
    /// <returns>True when the documented configuration constraints hold without external service qualification.</returns>
    public bool IsValid() =>
        Uri.TryCreate(Authority, UriKind.Absolute, out var authority) &&
        (authority.Scheme == Uri.UriSchemeHttps || AllowInsecureIsolatedAuthority && authority.Scheme == Uri.UriSchemeHttp) &&
        authority.UserInfo.Length == 0 && authority.Query.Length == 0 && authority.Fragment.Length == 0 &&
        IsToken(Audience) && IsToken(StatusScope) &&
        ClockSkewSeconds is >= 0 and <= 300 && MetadataTimeoutSeconds is >= 1 and <= 30 &&
        RefreshIntervalSeconds is >= 1 and <= 3600 && AutomaticRefreshIntervalSeconds is >= 300 and <= 86400;

    // RFC 6749 scope-token characters; also excludes whitespace so one value is exactly one audience/scope.
    /// <summary>Requires one bounded RFC 6749 token without whitespace.</summary>
    /// <param name="value">One configured machine scope or role token.</param>
    /// <returns>True only for one bounded permitted token without whitespace.</returns>
    private static bool IsToken(string value) => value.Length is >= 1 and <= 128 &&
        value.All(c => c is '\x21' or >= '\x23' and <= '\x5B' or >= '\x5D' and <= '\x7E');
}
