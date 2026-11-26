namespace OcrService.Application.Configuration;

public sealed class AzureDocumentIntelligenceOptions
{
    public const string SectionName = "AzureDocumentIntelligence";
    public string Endpoint { get; set; } = "";
    public string[] AllowedEndpointHosts { get; set; } = [];
    public string ResourceAlias { get; set; } = "";
    public string AuthenticationMode { get; set; } = "api-key";
    public string ApiKeyFile { get; set; } = "";
    public string ModelId { get; set; } = "prebuilt-read";
    public string ApiVersion { get; set; } = "2024-11-30";
    public double SubmissionTimeoutSeconds { get; set; }
    public double RequestTimeoutSeconds { get; set; }
    public double MaximumExecutionSeconds { get; set; } = 120;

    public bool IsValid() =>
        ModelId == "prebuilt-read" && ApiVersion == "2024-11-30" && AuthenticationMode == "api-key" &&
        !string.IsNullOrEmpty(ApiKeyFile) && !ApiKeyFile.Contains('\0') && Path.IsPathFullyQualified(ApiKeyFile) &&
        ResourceAlias is { Length: > 0 and <= 128 } && ResourceAlias.All(c =>
            c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_' or '.') &&
        double.IsFinite(MaximumExecutionSeconds) && MaximumExecutionSeconds is > 0 and <= 3600 &&
        ValidTimeout(SubmissionTimeoutSeconds) && ValidTimeout(RequestTimeoutSeconds) && ValidEndpoint();

    private bool ValidTimeout(double seconds) => double.IsFinite(seconds) && seconds > 0 && seconds <= MaximumExecutionSeconds;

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
