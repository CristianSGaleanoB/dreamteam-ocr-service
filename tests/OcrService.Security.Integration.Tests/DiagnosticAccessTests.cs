using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OcrService.Api.Tests;
using OcrService.Application;
using OcrService.Application.Jobs;
using PaperlessAcl.Contracts;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace OcrService.Security.Integration.Tests;

/// <summary>Real Keycloak tokens against the real host middleware. Requires the disposable lane
/// started by run-keycloak.py; missing configuration fails the run rather than skipping it.</summary>
public sealed class DiagnosticAccessTests(EngineWebApplicationFactory factory) : IClassFixture<EngineWebApplicationFactory>, IDisposable
{
    private const string Realm = "ocr-svc6";
    private static readonly Guid Known = Guid.Parse("6f1c2a43-7f5e-4d8b-9a51-1c2d3e4f5a6b");
    private static string KeycloakUrl => Required("SVC6_KEYCLOAK_URL");
    private static string Authority => $"{KeycloakUrl}/realms/{Realm}";
    private readonly HttpClient keycloak = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly List<IDisposable> hosts = [];

    private (HttpClient Client, CountingReader Reader) Start()
    {
        var reader = new CountingReader();
        var host = factory.WithWebHostBuilder(builder =>
        {
            foreach (var (key, value) in new Dictionary<string, string>
            {
                ["Diagnostics:Enabled"] = "true", ["Authentication:Authority"] = Authority,
                ["Authentication:AllowInsecureIsolatedAuthority"] = "true",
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

    private async Task<string> Token(string client, string? scope, string realm = Realm)
    {
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials", ["client_id"] = client, ["client_secret"] = Required("SVC6_CLIENT_SECRET")
        };
        if (scope is not null) form["scope"] = scope;
        using var response = await keycloak.PostAsync($"{KeycloakUrl}/realms/{realm}/protocol/openid-connect/token",
            new FormUrlEncodedContent(form));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("access_token").GetString()!;
    }

    private static Task<HttpResponseMessage> Get(HttpClient client, string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"/ocr/jobs/{Known}");
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client.SendAsync(request);
    }

    private static JsonElement Part(string token, int index) =>
        JsonSerializer.Deserialize<JsonElement>(Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Decode(token.Split('.')[index]));

    [Fact]
    public async Task AclAndOperatorClientsWithStatusScopeAreAuthorized()
    {
        var (client, reader) = Start();
        var acl = await Token("ocr-svc6-acl", "ocr.status.read");
        var operatorToken = await Token("ocr-svc6-operator", "ocr.status.read");

        Assert.Equal(HttpStatusCode.OK, (await Get(client, acl)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Get(client, operatorToken)).StatusCode);
        Assert.Equal("ocr-svc6-acl", Part(acl, 1).GetProperty("azp").GetString());
        Assert.Equal("ocr-svc6-operator", Part(operatorToken, 1).GetProperty("azp").GetString());
        Assert.Equal(2, reader.Calls);
    }

    [Fact]
    public async Task ResponseCarriesStateAndCorrelationButNoResultData()
    {
        var (client, _) = Start();
        var response = await Get(client, await Token("ocr-svc6-acl", "ocr.status.read"));
        var body = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        Assert.Equal("completed", json.RootElement.GetProperty("state").GetString());
        Assert.False(string.IsNullOrEmpty(json.RootElement.GetProperty("correlation_id").GetString()));
        Assert.DoesNotContain("synthetic transport test", body, StringComparison.Ordinal);
        Assert.DoesNotContain("text", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RealTokenRejectionsNeverReachTheHandler()
    {
        var (client, reader) = Start();
        var valid = await Token("ocr-svc6-acl", "ocr.status.read");
        var cases = new (string Name, string? Token, HttpStatusCode Expected)[]
        {
            ("missing", null, HttpStatusCode.Unauthorized),
            ("no-scope-requested", await Token("ocr-svc6-acl", null), HttpStatusCode.Forbidden),
            ("admin-scope-only", await Token("ocr-svc6-operator", "ocr.admin"), HttpStatusCode.Forbidden),
            ("no-audience-client", await Token("ocr-svc6-no-audience", "ocr.status.read"), HttpStatusCode.Unauthorized),
            ("foreign-realm", await Token("ocr-svc6-acl", "ocr.status.read", "ocr-svc6-foreign"), HttpStatusCode.Unauthorized),
            ("tampered-signature", valid[..^4] + (valid[^4] == 'A' ? "BBBB" : "AAAA"), HttpStatusCode.Unauthorized),
            ("tampered-scope-claim", Forge(valid), HttpStatusCode.Unauthorized)
        };
        foreach (var (name, token, expected) in cases)
            Assert.True((await Get(client, token)).StatusCode == expected, name);
        Assert.Equal(0, reader.Calls);
        Assert.False(Part(cases[1].Token!, 1).TryGetProperty("scope", out var scope) &&
            scope.GetString()!.Split(' ').Contains("ocr.status.read"));
    }

    [Fact]
    public async Task ExpiredRealTokenIsRejected()
    {
        var (client, reader) = Start();
        Assert.Equal(HttpStatusCode.OK, (await Get(client, await Token("ocr-svc6-acl", "ocr.status.read"))).StatusCode);
        var token = await Token("ocr-svc6-short-lived", "ocr.status.read");
        var payload = Part(token, 1);
        var expires = DateTimeOffset.FromUnixTimeSeconds(payload.GetProperty("exp").GetInt64());
        Assert.True(expires - DateTimeOffset.FromUnixTimeSeconds(payload.GetProperty("iat").GetInt64()) <= TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.OK, (await Get(client, token)).StatusCode);
        var remaining = expires - DateTimeOffset.UtcNow + TimeSpan.FromSeconds(2);
        if (remaining > TimeSpan.Zero) await Task.Delay(remaining);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(client, token)).StatusCode);
        Assert.Equal(2, reader.Calls);
    }

    [Fact]
    public async Task RealSigningKeyRotationIsPickedUpAfterOneFailClosedRequest()
    {
        var (client, reader) = Start();
        var before = await Token("ocr-svc6-acl", "ocr.status.read");
        Assert.Equal(HttpStatusCode.OK, (await Get(client, before)).StatusCode);

        await AddActiveSigningKey();
        var after = await Token("ocr-svc6-acl", "ocr.status.read");
        Assert.NotEqual(Part(before, 0).GetProperty("kid").GetString(), Part(after, 0).GetProperty("kid").GetString());
        await Task.Delay(TimeSpan.FromSeconds(1.2));

        // The first new-kid request fails closed and requests a refresh. Refreshed keys may arrive a
        // little later, so further rejections are tolerated within a bounded window; none runs the handler.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(client, after)).StatusCode);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        HttpStatusCode status;
        while ((status = (await Get(client, after)).StatusCode) == HttpStatusCode.Unauthorized && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(TimeSpan.FromMilliseconds(1100));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(HttpStatusCode.OK, (await Get(client, before)).StatusCode);
        Assert.Equal(3, reader.Calls);
    }

    private async Task AddActiveSigningKey()
    {
        using var login = await keycloak.PostAsync($"{KeycloakUrl}/realms/master/protocol/openid-connect/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "password", ["client_id"] = "admin-cli",
                ["username"] = Required("SVC6_ADMIN_USERNAME"), ["password"] = Required("SVC6_ADMIN_PASSWORD")
            }));
        login.EnsureSuccessStatusCode();
        var admin = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("access_token").GetString();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{KeycloakUrl}/admin/realms/{Realm}/components")
        {
            Content = JsonContent.Create(new
            {
                name = "svc6-rotated-rsa", providerId = "rsa-generated", providerType = "org.keycloak.keys.KeyProvider",
                parentId = Realm,
                config = new Dictionary<string, string[]>
                {
                    ["priority"] = ["500"], ["keySize"] = ["2048"], ["active"] = ["true"], ["enabled"] = ["true"],
                    ["algorithm"] = ["RS256"]
                }
            })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", admin);
        using var created = await keycloak.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
    }

    private static string Forge(string token)
    {
        var parts = token.Split('.');
        var payload = Encoding.UTF8.GetString(Microsoft.IdentityModel.Tokens.Base64UrlEncoder.DecodeBytes(parts[1]))
            .Replace("\"scope\":\"", "\"scope\":\"ocr.admin ", StringComparison.Ordinal);
        return $"{parts[0]}.{Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Encode(payload)}.{parts[2]}";
    }

    private static string Required(string name) => Environment.GetEnvironmentVariable(name)
        ?? throw new InvalidOperationException($"{name} is required; run run-keycloak.py.");

    public void Dispose()
    {
        foreach (var host in hosts) host.Dispose();
        keycloak.Dispose();
    }

    private sealed class CountingReader : IJobStatusReader
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);

        public async Task<JobStatusRecord?> ReadLatestAsync(Guid requestId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            var catalog = Path.Combine(AppContext.BaseDirectory, "contracts", "catalog");
            var contracts = new EventContracts(catalog);
            using var vectors = JsonDocument.Parse(File.ReadAllText(Path.Combine(catalog, "vectors", "events.v1.json")));
            var request = contracts.Read(vectors.RootElement[0].GetProperty("instance").GetRawText()) with { RequestId = Known.ToString() };
            var outcome = await new TransportTestProcessor(contracts, true).ProcessAsync(request, cancellationToken);
            return new(new JobKey(Known, request.AttemptGeneration), contracts.Write(request), JobState.Completed,
                contracts.Write(outcome), DateTimeOffset.UtcNow.AddSeconds(-2), DateTimeOffset.UtcNow);
        }
    }
}
