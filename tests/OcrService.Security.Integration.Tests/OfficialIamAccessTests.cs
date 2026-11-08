using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OcrService.Api.Tests;
using OcrService.Application.Jobs;

namespace OcrService.Security.Integration.Tests;

/// <summary>Official realm and TLS configuration against the unchanged API authentication
/// middleware. The empty status reader observes authorization; this lane never executes OCR.</summary>
public sealed class OfficialIamAccessTests(EngineWebApplicationFactory factory)
    : IClassFixture<EngineWebApplicationFactory>, IDisposable
{
    private readonly HttpClient iam = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly List<IDisposable> hosts = [];
    private static string Authority => Required("OFFICIAL_IAM_AUTHORITY");

    private (HttpClient Client, EmptyReader Reader) Start()
    {
        var reader = new EmptyReader();
        var host = factory.WithWebHostBuilder(builder =>
        {
            foreach (var (key, value) in new Dictionary<string, string>
            {
                ["Diagnostics:Enabled"] = "true", ["Authentication:Authority"] = Authority,
                ["Authentication:AllowInsecureIsolatedAuthority"] = "false",
                ["Authentication:Audience"] = "ocr-service", ["Authentication:StatusScope"] = "ocr.status.read",
                ["Authentication:ClockSkewSeconds"] = "0", ["Authentication:MetadataTimeoutSeconds"] = "15",
                ["Authentication:RefreshIntervalSeconds"] = "1", ["Authentication:AutomaticRefreshIntervalSeconds"] = "3600",
                ["ConnectionStrings:OcrDb"] = "Host=127.0.0.1;Port=1;Database=ocr_jobs;Username=svc6_runtime;SSL Mode=Disable",
                ["Database:IsolatedSynthetic"] = "true", ["Database:AllowUnencryptedIsolatedDatabase"] = "true"
            }) builder.UseSetting(key, value);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IJobStatusReader>();
                services.AddSingleton<IJobStatusReader>(reader);
            });
        });
        hosts.Add(host);
        return (host.CreateClient(), reader);
    }

    private async Task<HttpResponseMessage> Credentials(string client, string secret, string? scope)
    {
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials", ["client_id"] = client, ["client_secret"] = secret
        };
        if (scope is not null) form["scope"] = scope;
        return await iam.PostAsync($"{Authority}/protocol/openid-connect/token", new FormUrlEncodedContent(form));
    }

    private async Task<string> Token(string client, string? scope = "ocr.status.read")
    {
        var secret = Required(client == "ocr-svc6-acl" ? "OFFICIAL_IAM_ACL_SECRET" : "OFFICIAL_IAM_OPERATOR_SECRET");
        using var response = await Credentials(client, secret, scope);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("access_token").GetString()!;
    }

    private static Task<HttpResponseMessage> Status(HttpClient client, string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/ocr/jobs/6f1c2a43-7f5e-4d8b-9a51-1c2d3e4f5a6b");
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client.SendAsync(request);
    }

    [Fact]
    public async Task DiscoveryAndSigningKeysUseTheOfficialHttpsIssuer()
    {
        var metadata = await iam.GetFromJsonAsync<JsonElement>($"{Authority}/.well-known/openid-configuration");
        Assert.StartsWith("https://keycloak:", Authority, StringComparison.Ordinal);
        Assert.Equal(Authority, metadata.GetProperty("issuer").GetString());
        var jwks = metadata.GetProperty("jwks_uri").GetString()!;
        Assert.StartsWith(Authority + "/", jwks, StringComparison.Ordinal);
        var keys = await iam.GetFromJsonAsync<JsonElement>(jwks);
        Assert.Contains(keys.GetProperty("keys").EnumerateArray(), key => key.GetProperty("alg").GetString() == "RS256");
    }

    [Fact]
    public async Task SeparateOfficialClientsReachStatusWithoutAdminOrResultAuthority()
    {
        var (client, reader) = Start();
        foreach (var caller in new[] { "ocr-svc6-acl", "ocr-svc6-operator" })
        {
            var token = await Token(caller);
            var payload = JsonSerializer.Deserialize<JsonElement>(Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Decode(token.Split('.')[1]));
            Assert.Equal(caller, payload.GetProperty("azp").GetString());
            Assert.Equal("ocr-service", payload.GetProperty("aud").GetString());
            Assert.Equal("ocr.status.read", payload.GetProperty("scope").GetString());
            Assert.InRange(payload.GetProperty("exp").GetInt64() - payload.GetProperty("iat").GetInt64(), 1, 60);
            using var response = await Status(client, token);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("", await response.Content.ReadAsStringAsync());
        }
        Assert.Equal(2, reader.Calls);
    }

    [Fact]
    public async Task MissingMalformedTamperedAndUnscopedTokensNeverReachStatus()
    {
        var (client, reader) = Start();
        var valid = await Token("ocr-svc6-acl");
        foreach (var token in new string?[] { null, "malformed", valid[..^4] + "!!!!" })
        {
            using var response = await Status(client, token);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("", await response.Content.ReadAsStringAsync());
            Assert.DoesNotContain("error_description", string.Join(" ", response.Headers.WwwAuthenticate));
        }
        using var unscoped = await Status(client, await Token("ocr-svc6-acl", null));
        Assert.Equal(HttpStatusCode.Forbidden, unscoped.StatusCode);
        using var headers = new HttpRequestMessage(HttpMethod.Get, "/ocr/jobs/6f1c2a43-7f5e-4d8b-9a51-1c2d3e4f5a6b");
        headers.Headers.Add("X-User-Id", "1");
        headers.Headers.Add("X-Forwarded-User", "admin");
        using var arbitraryIdentity = await client.SendAsync(headers);
        Assert.Equal(HttpStatusCode.Unauthorized, arbitraryIdentity.StatusCode);
        Assert.Equal(0, reader.Calls);
    }

    [Fact]
    public async Task InternalPlainHttpListenerIsDisabled()
    {
        using var connection = new TcpClient();
        await Assert.ThrowsAsync<SocketException>(async () =>
            await connection.ConnectAsync("keycloak", 8080).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task OfficialClientSecretsAreNotInterchangeable()
    {
        using var acl = await Credentials("ocr-svc6-acl", Required("OFFICIAL_IAM_OPERATOR_SECRET"), "ocr.status.read");
        using var op = await Credentials("ocr-svc6-operator", Required("OFFICIAL_IAM_ACL_SECRET"), "ocr.status.read");
        Assert.Equal(HttpStatusCode.Unauthorized, acl.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, op.StatusCode);
    }

    [Fact]
    public async Task DjangoMachineClientHasOnlyItsApprovedConnectorAudienceAndOptionalScope()
    {
        foreach (var scope in new string?[] { "ocr.dispatch", null })
        {
            using var response = await Credentials("paperless-django-ocr", Required("OFFICIAL_IAM_DJANGO_SECRET"), scope);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("access_token").GetString()!;
            var payload = JsonSerializer.Deserialize<JsonElement>(Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Decode(token.Split('.')[1]));
            Assert.Equal("paperless-django-ocr", payload.GetProperty("azp").GetString());
            Assert.Equal("paperless-acl", payload.GetProperty("aud").GetString());
            Assert.Equal(scope ?? "", payload.GetProperty("scope").GetString());
            Assert.InRange(payload.GetProperty("exp").GetInt64() - payload.GetProperty("iat").GetInt64(), 1, 60);
            var (client, reader) = Start();
            using var denied = await Status(client, token);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            Assert.Equal(0, reader.Calls);
        }
    }

    [Fact]
    public async Task DiagnosticsClientsCannotAcquireProcessingScopeOrUseDjangoCredential()
    {
        foreach (var caller in new[] { "ocr-svc6-acl", "ocr-svc6-operator" })
        {
            var secret = Required(caller == "ocr-svc6-acl" ? "OFFICIAL_IAM_ACL_SECRET" : "OFFICIAL_IAM_OPERATOR_SECRET");
            using var unassigned = await Credentials(caller, secret, "ocr.dispatch");
            Assert.Equal(HttpStatusCode.BadRequest, unassigned.StatusCode);
            using var wrongSecret = await Credentials(caller, Required("OFFICIAL_IAM_DJANGO_SECRET"), "ocr.status.read");
            Assert.Equal(HttpStatusCode.Unauthorized, wrongSecret.StatusCode);
        }
    }

    [Fact]
    public async Task ExpiredOfficialTokenIsRejectedAfterItsActualExpiry()
    {
        var (client, reader) = Start();
        var token = await Token("ocr-svc6-acl");
        using var accepted = await Status(client, token);
        Assert.Equal(HttpStatusCode.NotFound, accepted.StatusCode);
        var payload = JsonSerializer.Deserialize<JsonElement>(Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Decode(token.Split('.')[1]));
        var remaining = DateTimeOffset.FromUnixTimeSeconds(payload.GetProperty("exp").GetInt64()) - DateTimeOffset.UtcNow;
        if (remaining > TimeSpan.Zero) await Task.Delay(remaining + TimeSpan.FromSeconds(2));
        using var expired = await Status(client, token);
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
        Assert.Equal(1, reader.Calls);
    }

    private static string Required(string name) => Environment.GetEnvironmentVariable(name)
        ?? throw new InvalidOperationException($"{name} is required; run run-official-iam.py.");

    public void Dispose()
    {
        foreach (var host in hosts) host.Dispose();
        iam.Dispose();
    }

    private sealed class EmptyReader : IJobStatusReader
    {
        public int Calls { get; private set; }
        public Task<JobStatusRecord?> ReadLatestAsync(Guid requestId, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult<JobStatusRecord?>(null);
        }
    }
}
