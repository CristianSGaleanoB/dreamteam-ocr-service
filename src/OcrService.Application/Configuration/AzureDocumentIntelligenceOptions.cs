namespace OcrService.Application.Configuration;

/// <summary>Validated endpoint, API/model and bounded request settings for the optional Azure adapter.</summary>
public sealed class AzureDocumentIntelligenceOptions
{
    /// <summary>Configuration section used to bind this options object.</summary>
    public const string SectionName = "AzureDocumentIntelligence";
    /// <summary>Configured service endpoint, validated before use.</summary>
    public string Endpoint { get; set; } = "";
    /// <summary>Explicit DNS host allowlist for the HTTPS Azure endpoint.</summary>
    public string[] AllowedEndpointHosts { get; set; } = [];
    /// <summary>Non-secret resource identity retained with provider checkpoints.</summary>
    public string ResourceAlias { get; set; } = "";
    /// <summary>Selected Azure authentication mechanism; validation currently accepts api-key only.</summary>
    public string AuthenticationMode { get; set; } = "api-key";
    /// <summary>Absolute path to the private Azure credential file; never the credential value.</summary>
    public string ApiKeyFile { get; set; } = "";
    /// <summary>Required Azure recognition model identifier.</summary>
    public string ModelId { get; set; } = "prebuilt-read";
    /// <summary>Required Azure REST API version retained for recovery.</summary>
    public string ApiVersion { get; set; } = "2024-11-30";
    /// <summary>Maximum wait for a submission attempt, in seconds; a timeout can leave acceptance uncertain.</summary>
    public double SubmissionTimeoutSeconds { get; set; }
    /// <summary>Maximum wait for a remote read attempt, in seconds.</summary>
    public double RequestTimeoutSeconds { get; set; }
    /// <summary>Upper bound on the cloud execution window, in seconds.</summary>
    public double MaximumExecutionSeconds { get; set; } = 120;

    /// <summary>Checks the configured paths, identities and finite limits required by this options boundary without contacting external services.</summary>
    /// <returns>True when the documented configuration constraints hold without external service qualification.</returns>
    public bool IsValid() =>
        ModelId == "prebuilt-read" && ApiVersion == "2024-11-30" && AuthenticationMode == "api-key" &&
        !string.IsNullOrEmpty(ApiKeyFile) && !ApiKeyFile.Contains('\0') && Path.IsPathFullyQualified(ApiKeyFile) &&
        ResourceAlias is { Length: > 0 and <= 128 } && ResourceAlias.All(c =>
            c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_' or '.') &&
        double.IsFinite(MaximumExecutionSeconds) && MaximumExecutionSeconds is > 0 and <= 3600 &&
        ValidTimeout(SubmissionTimeoutSeconds) && ValidTimeout(RequestTimeoutSeconds) && ValidEndpoint();

    /// <summary>Requires a finite positive attempt timeout within the execution window.</summary>
    /// <param name="seconds">Timeout to validate, in seconds.</param>
    /// <returns>True only for a finite positive timeout within the retained execution window.</returns>
    private bool ValidTimeout(double seconds) => double.IsFinite(seconds) && seconds > 0 && seconds <= MaximumExecutionSeconds;

    /// <summary>Requires an allowlisted DNS HTTPS root endpoint without user information, redirects or query components.</summary>
    /// <returns>True only for the configured allowlisted HTTPS DNS root endpoint.</returns>
    private bool ValidEndpoint()
    {
        if (string.IsNullOrEmpty(Endpoint) || Endpoint != Endpoint.Trim() || Endpoint.Contains('\\') || Endpoint.Contains('@') ||
            !Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort || uri.HostNameType != UriHostNameType.Dns || uri.UserInfo.Length != 0 ||
            uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            AllowedEndpointHosts is not { Length: > 0 }) return false;
        return AllowedEndpointHosts.All(host => !string.IsNullOrEmpty(host) && Uri.CheckHostName(host) == UriHostNameType.Dns &&
                host.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '.')) &&
            AllowedEndpointHosts.Distinct(StringComparer.OrdinalIgnoreCase).Count() == AllowedEndpointHosts.Length &&
            AllowedEndpointHosts.Contains(uri.IdnHost, StringComparer.OrdinalIgnoreCase);
    }
}
