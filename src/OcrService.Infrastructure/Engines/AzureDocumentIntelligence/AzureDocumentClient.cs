using System.Security.Cryptography;
using System.Text;
using Azure;
using Azure.AI.DocumentIntelligence;
using Azure.Core.Pipeline;
using OcrService.Application.Configuration;

namespace OcrService.Infrastructure.Engines.AzureDocumentIntelligence;

public sealed partial class AzureDocumentClient : IDisposable
{
    private readonly HttpClient http;
    private readonly AzureDocumentIntelligenceOptions configuration;
    public DocumentIntelligenceClient Client { get; }

    private AzureDocumentClient(HttpClient http, DocumentIntelligenceClient client, AzureDocumentIntelligenceOptions configuration)
    {
        this.http = http;
        Client = client;
        this.configuration = configuration;
    }

    /// <summary>Creates an unregistered client without sending a request. The caller owns its lifetime.</summary>
    public static async Task<AzureDocumentClient> CreateAsync(AzureDocumentIntelligenceOptions options,
        HttpMessageHandler? handler = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        var saved = new AzureDocumentIntelligenceOptions
        {
            Endpoint = options.Endpoint, AllowedEndpointHosts = options.AllowedEndpointHosts?.ToArray()!,
            ResourceAlias = options.ResourceAlias, AuthenticationMode = options.AuthenticationMode,
            ApiKeyFile = options.ApiKeyFile, ModelId = options.ModelId, ApiVersion = options.ApiVersion,
            SubmissionTimeoutSeconds = options.SubmissionTimeoutSeconds, RequestTimeoutSeconds = options.RequestTimeoutSeconds,
            MaximumExecutionSeconds = options.MaximumExecutionSeconds
        };
        if (!saved.IsValid()) throw new ArgumentException("Invalid Azure OCR configuration.", nameof(options));
        var endpoint = new Uri(saved.Endpoint, UriKind.Absolute);
        var key = await ReadKeyAsync(saved.ApiKeyFile, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false }, true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        try
        {
            var sdk = new DocumentIntelligenceClientOptions(DocumentIntelligenceClientOptions.ServiceVersion.V2024_11_30)
            {
                Transport = new HttpClientTransport(http)
            };
            // Durable orchestration owns retries; an uncertain POST must never be replayed by the SDK.
            sdk.Retry.MaxRetries = 0;
            sdk.Retry.NetworkTimeout = TimeSpan.FromSeconds(Math.Min(saved.SubmissionTimeoutSeconds, saved.RequestTimeoutSeconds));
            sdk.Diagnostics.IsLoggingEnabled = false;
            sdk.Diagnostics.IsLoggingContentEnabled = false;
            sdk.Diagnostics.IsDistributedTracingEnabled = false;
            return new AzureDocumentClient(http, new DocumentIntelligenceClient(endpoint, new AzureKeyCredential(key), sdk), saved);
        }
        catch { http.Dispose(); throw; }
    }

    private static async Task<string> ReadKeyAsync(string path, CancellationToken ct)
    {
        var buffer = new byte[4097];
        try
        {
            // Live use requires the reviewed Linux read-only secret mount. Do not accept a link or a shared key file.
            if (OperatingSystem.IsWindows()) throw new NotSupportedException();
            var info = new FileInfo(path);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.Length is <= 0 or > 4096)
                throw new IOException();
            for (var parent = info.Directory; parent is not null; parent = parent.Parent)
                if (parent.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
            await using var stream = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan
            });
            var mode = File.GetUnixFileMode(stream.SafeFileHandle);
            if ((mode & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0 || (mode & UnixFileMode.UserRead) == 0)
                throw new IOException();
            var count = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken: ct);
            if (count is 0 or > 4096) throw new IOException();
            while (count > 0 && buffer[count - 1] is 10 or 13) count--;
            if (count == 0 || buffer.AsSpan(0, count).ContainsAnyExceptInRange((byte)33, (byte)126)) throw new IOException();
            return Encoding.ASCII.GetString(buffer, 0, count);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            throw new InvalidOperationException("Azure OCR credentials are unavailable or invalid.");
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    public void Dispose() => http.Dispose();
}
