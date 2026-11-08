namespace OcrService.Api;

/// <summary>Bearer validation for the diagnostics surface only (A9, 2026-11-05). A diagnostics token
/// never grants broker, artifact or document authority. Timing values have no defaults: enabling
/// diagnostics requires explicit configuration, otherwise startup fails.</summary>
public sealed class DiagnosticsAuthenticationOptions
{
    public const string Section = "Authentication";

    public string Authority { get; set; } = "";
    public string Audience { get; set; } = "";
    public string StatusScope { get; set; } = "";
    public int ClockSkewSeconds { get; set; } = -1;
    public int MetadataTimeoutSeconds { get; set; }
    public int RefreshIntervalSeconds { get; set; }
    public int AutomaticRefreshIntervalSeconds { get; set; }

    /// <summary>Permits plain-HTTP metadata only for disposable isolated test identity providers.
    /// Must never be set in deployment configuration.</summary>
    public bool AllowInsecureIsolatedAuthority { get; set; }

    public bool IsValid() =>
        Uri.TryCreate(Authority, UriKind.Absolute, out var authority) &&
        (authority.Scheme == Uri.UriSchemeHttps || AllowInsecureIsolatedAuthority && authority.Scheme == Uri.UriSchemeHttp) &&
        authority.UserInfo.Length == 0 && authority.Query.Length == 0 && authority.Fragment.Length == 0 &&
        IsToken(Audience) && IsToken(StatusScope) &&
        ClockSkewSeconds is >= 0 and <= 300 && MetadataTimeoutSeconds is >= 1 and <= 30 &&
        RefreshIntervalSeconds is >= 1 and <= 3600 && AutomaticRefreshIntervalSeconds is >= 300 and <= 86400;

    // RFC 6749 scope-token characters; also excludes whitespace so one value is exactly one audience/scope.
    private static bool IsToken(string value) => value.Length is >= 1 and <= 128 &&
        value.All(c => c is '\x21' or >= '\x23' and <= '\x5B' or >= '\x5D' and <= '\x7E');
}
