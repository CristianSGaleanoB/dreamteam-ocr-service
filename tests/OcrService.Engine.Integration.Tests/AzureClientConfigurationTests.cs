using System.Net;
using Azure;
using Azure.AI.DocumentIntelligence;
using OcrService.Application.Configuration;
using OcrService.Infrastructure.Engines.AzureDocumentIntelligence;

namespace OcrService.Engine.Integration.Tests;

public sealed class AzureClientConfigurationTests
{
    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.0.0.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("198.51.100.1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("2001::7f00:1", false)]
    [InlineData("2002:7f00:1::", false)]
    [InlineData("3fff::1", false)]
    [InlineData("8.8.8.8", true)]
    [InlineData("2606:4700::1111", true)]
    public void RuntimeConnectionsRejectPrivateMetadataAndTransitionAddresses(string address, bool expected)
    {
        var policy = typeof(AzureDocumentClient).GetMethod("IsPublic", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        Assert.Equal(expected, policy.Invoke(null, [IPAddress.Parse(address)]));
    }

    [Fact]
    public async Task CreatingClientDoesNotSendRequestsOrInitializeAnOcrEngine()
    {
        using var key = new SyntheticKey();
        using var handler = new RejectingHandler(HttpStatusCode.Unauthorized);
        using var client = await AzureDocumentClient.CreateAsync(Options(key.Path), handler);
        Assert.NotNull(client.Client);
        Assert.Equal(0, handler.Attempts);
    }

    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(302)]
    public async Task SdkDoesNotMultiplySubmissionAttemptsOrFollowRedirects(int status)
    {
        using var key = new SyntheticKey();
        using var handler = new RejectingHandler((HttpStatusCode)status);
        using var client = await AzureDocumentClient.CreateAsync(Options(key.Path), handler);
        await Assert.ThrowsAsync<RequestFailedException>(() => client.Client.AnalyzeDocumentAsync(WaitUntil.Started,
            new AnalyzeDocumentOptions("prebuilt-read", BinaryData.FromBytes("synthetic"u8.ToArray()))));
        Assert.Equal(1, handler.Attempts);
        Assert.True(handler.SawCredential);
        Assert.Equal("synthetic-resource.example.test", handler.LastUri!.Host);
        Assert.Contains("api-version=2024-11-30", handler.LastUri.Query);
    }

    [Fact]
    public async Task InvalidEndpointIsRejectedBeforeReadingCredentialsOrSendingAnything()
    {
        using var handler = new RejectingHandler(HttpStatusCode.OK);
        var options = Options("/nonexistent/synthetic-key"); options.Endpoint = "http://unapproved.invalid";
        var error = await Assert.ThrowsAsync<ArgumentException>(() => AzureDocumentClient.CreateAsync(options, handler));
        Assert.DoesNotContain(options.ApiKeyFile, error.ToString());
        Assert.DoesNotContain("unapproved", error.ToString());
        Assert.Equal(0, handler.Attempts);
    }

    [Theory]
    [InlineData("")]
    [InlineData("dummy\ninjected")]
    [InlineData(" dummy")]
    [InlineData("dümmy")]
    public async Task InvalidSecretContentsProduceOnlySafeConfigurationFailure(string value)
    {
        using var key = new SyntheticKey(value);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => AzureDocumentClient.CreateAsync(Options(key.Path)));
        Assert.Equal("Azure OCR credentials are unavailable or invalid.", error.Message);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(key.Path, error.ToString());
    }

    [Fact]
    public async Task MissingSecretDoesNotExposeItsPathInAnInnerException()
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "missing-synthetic-key-" + Guid.NewGuid());
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => AzureDocumentClient.CreateAsync(Options(path)));
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(path, error.ToString());
    }

    [Fact]
    public async Task OversizedSecretIsRejectedWithoutAnUnboundedRead()
    {
        using var key = new SyntheticKey(new string('x', 4097));
        await Assert.ThrowsAsync<InvalidOperationException>(() => AzureDocumentClient.CreateAsync(Options(key.Path)));
    }

    [Fact]
    public async Task UnixGroupReadableOrSymbolicLinkSecretIsRejected()
    {
        if (OperatingSystem.IsWindows()) return;
        using var key = new SyntheticKey();
        File.SetUnixFileMode(key.Path, UnixFileMode.UserRead | UnixFileMode.GroupRead);
        await Assert.ThrowsAsync<InvalidOperationException>(() => AzureDocumentClient.CreateAsync(Options(key.Path)));
        File.SetUnixFileMode(key.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var link = key.Path + ".link";
        File.CreateSymbolicLink(link, key.Path);
        try { await Assert.ThrowsAsync<InvalidOperationException>(() => AzureDocumentClient.CreateAsync(Options(link))); }
        finally { File.Delete(link); }
    }

    [Fact]
    public async Task CancellationBeforeInitializationDoesNotReadSecretOrCreateClient()
    {
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        using var handler = new RejectingHandler(HttpStatusCode.OK);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AzureDocumentClient.CreateAsync(Options("/missing/synthetic-key"), handler, cancellation.Token));
        Assert.Equal(0, handler.Attempts);
    }

    private static AzureDocumentIntelligenceOptions Options(string path) => new()
    {
        Endpoint = "https://synthetic-resource.example.test/", AllowedEndpointHosts = ["synthetic-resource.example.test"],
        ResourceAlias = "synthetic-resource", ApiKeyFile = path, SubmissionTimeoutSeconds = 10, RequestTimeoutSeconds = 10
    };

    private sealed class RejectingHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public int Attempts { get; private set; }
        public bool SawCredential { get; private set; }
        public Uri? LastUri { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Attempts++; LastUri = request.RequestUri;
            SawCredential = request.Headers.Contains("Ocp-Apim-Subscription-Key");
            var response = new HttpResponseMessage(status)
            {
                Content = new StringContent("{\"error\":{\"code\":\"SyntheticError\",\"message\":\"synthetic failure\"}}")
            };
            response.Headers.TryAddWithoutValidation("Retry-After", "1");
            response.Headers.Location = new Uri("https://unapproved.example.test/");
            return Task.FromResult(response);
        }
    }

    private sealed class SyntheticKey : IDisposable
    {
        private readonly string directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "adi-test-key-" + Guid.NewGuid());
        public string Path { get; }
        public SyntheticKey(string value = "synthetic-test-key\n")
        {
            Directory.CreateDirectory(directory);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Path = System.IO.Path.Combine(directory, "key");
            File.WriteAllText(Path, value);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        public void Dispose() => Directory.Delete(directory, true);
    }
}
