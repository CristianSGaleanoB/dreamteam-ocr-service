using System.Security.Cryptography;
using System.Text;
using Azure;
using Azure.AI.DocumentIntelligence;
using Azure.Core.Pipeline;
using OcrService.Application.Configuration;

namespace OcrService.Infrastructure.Engines.AzureDocumentIntelligence;

/// <summary>Owns the validated Azure SDK pipeline and performs individual bounded recognition requests.</summary>
/// <remarks>The factory disables SDK retries and content logging. Durable execution owns submission reservations, polling budgets and retry scheduling. This adapter neither publishes outcomes nor applies document state; caller cancellation is propagated and an attempt timeout can leave POST acceptance ambiguous.</remarks>
public sealed partial class AzureDocumentClient : IDisposable
{
    /// <summary>Owned HTTP transport with redirects, proxy use and cookies disabled by the production factory.</summary>
    private readonly HttpClient http;
    /// <summary>Validated copied endpoint, resource, model and timeout binding retained by this client.</summary>
    private readonly AzureDocumentIntelligenceOptions configuration;
    /// <summary>SDK client whose pipeline supplies authentication without owning durable polling or retries.</summary>
    public DocumentIntelligenceClient Client { get; }

    /// <summary>Retains the owned transport, configured SDK client and validated provider binding.</summary>
    /// <param name="http">Owned HTTP transport whose lifetime is transferred to this adapter.</param>
    /// <param name="client">Azure SDK client using the configured authenticated HTTP pipeline.</param>
    /// <param name="configuration">Validated copied Azure endpoint, resource/model identity and request timeout settings.</param>
    private AzureDocumentClient(HttpClient http, DocumentIntelligenceClient client, AzureDocumentIntelligenceOptions configuration)
    {
        this.http = http;
        Client = client;
        this.configuration = configuration;
    }

    /// <summary>Creates an unregistered client without sending a request. The caller owns its lifetime.</summary>
    /// <param name="options">Endpoint allowlist, resource/model binding, credential-file location and finite Azure call limits.</param>
    /// <param name="handler">Optional HTTP handler for isolated verification; production uses the validated default transport.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding a configured client whose HTTP lifetime belongs to the caller; no recognition request is sent by construction.</returns>
    /// <exception cref="ArgumentNullException">The required provider configuration is absent.</exception>
    /// <exception cref="ArgumentException">The endpoint, model binding or finite call limits are invalid.</exception>
    /// <exception cref="InvalidOperationException">The configured private credential file is unavailable or fails validation.</exception>
    /// <exception cref="OperationCanceledException">The supplied cancellation token cancels client construction or the credential read.</exception>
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

    /// <summary>Reads a bounded private Linux credential file, rejecting links and shared permissions and clearing the temporary byte buffer.</summary>
    /// <param name="path">Private file path read or measured by this operation.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the validated credential used only by the SDK client; callers must never log or expose it.</returns>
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

    /// <summary>Disposes the owned HTTP transport.</summary>
    public void Dispose() => http.Dispose();
}
