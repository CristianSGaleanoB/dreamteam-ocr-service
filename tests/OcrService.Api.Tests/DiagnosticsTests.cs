using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using OcrService.Application;
using OcrService.Application.Jobs;
using PaperlessAcl.Contracts;

namespace OcrService.Api.Tests;

public sealed class DiagnosticsTests(EngineWebApplicationFactory factory) : IClassFixture<EngineWebApplicationFactory>
{
    private static readonly Guid Known = Guid.Parse("6f1c2a43-7f5e-4d8b-9a51-1c2d3e4f5a6b");
    private static readonly JobStatus KnownStatus = new(Known, 3, DiagnosticJobState.Failed,
        "0b9f3c1e-2d4a-4e6f-8a7b-9c0d1e2f3a4b", "processing_failed", "SYNTHETIC_FAILURE",
        new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 11, 5, 10, 0, 3, TimeSpan.Zero));

    private static Dictionary<string, string?> Settings() => new()
    {
        ["Diagnostics:Enabled"] = "true",
        ["Authentication:Authority"] = FakeIdentityProvider.Authority,
        ["Authentication:Audience"] = "ocr-service",
        ["Authentication:StatusScope"] = "ocr.status.read",
        ["Authentication:ClockSkewSeconds"] = "0",
        ["Authentication:MetadataTimeoutSeconds"] = "3",
        ["Authentication:AutomaticRefreshIntervalSeconds"] = "3600",
        ["Authentication:RefreshIntervalSeconds"] = "1",
        ["ConnectionStrings:OcrDb"] = "Host=127.0.0.1;Port=1;Database=ocr_jobs;Username=svc6_runtime;SSL Mode=Disable",
        ["Database:IsolatedSynthetic"] = "true",
        ["Database:AllowUnencryptedIsolatedDatabase"] = "true",
        ["Database:ConnectionTimeoutSeconds"] = "1"
    };

    private (WebApplicationFactory<Program> Host, FakeIdentityProvider Idp, CountingReader Reader) Start(
        Action<Dictionary<string, string?>>? adjust = null, Exception? storageFailure = null)
    {
        var settings = Settings();
        adjust?.Invoke(settings);
        var idp = new FakeIdentityProvider(settings["Authentication:Authority"]!);
        var reader = new CountingReader(storageFailure);
        var host = factory.WithWebHostBuilder(builder =>
        {
            // Host settings are visible to Program's eager Diagnostics:Enabled read; app-configuration callbacks are not.
            foreach (var (key, value) in settings) builder.UseSetting(key, value);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IJobStatusReader>();
                services.AddSingleton<IJobStatusReader>(reader);
                services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme,
                    options => options.BackchannelHttpHandler = idp);
            });
        });
        return (host, idp, reader);
    }

    private static Task<HttpResponseMessage> Get(HttpClient client, string? token, Guid? id = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"/ocr/jobs/{id ?? Known}");
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client.SendAsync(request);
    }

    [Fact]
    public async Task AuthorizedStatusReadReturnsOnlySafeDiagnosticFields()
    {
        var (host, idp, reader) = Start();
        using var _ = host;
        var response = await Get(host.CreateClient(), idp.Token());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(
            ["attempt_generation", "correlation_id", "created_at", "failure_category", "failure_code", "request_id", "state", "updated_at"],
            body.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("failed", body.RootElement.GetProperty("state").GetString());
        Assert.Equal(Known.ToString(), body.RootElement.GetProperty("request_id").GetString());
        Assert.Equal(3, body.RootElement.GetProperty("attempt_generation").GetInt64());
        Assert.Equal("SYNTHETIC_FAILURE", body.RootElement.GetProperty("failure_code").GetString());
        Assert.Equal(1, reader.Calls);
    }

    [Fact]
    public async Task AuthorizedReadOfUnknownRequestReturnsNotFound()
    {
        var (host, idp, reader) = Start();
        using var _ = host;
        var response = await Get(host.CreateClient(), idp.Token(), Guid.NewGuid());
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(1, reader.Calls);
    }

    public static TheoryData<string, HttpStatusCode> Rejections() => new()
    {
        { "missing", HttpStatusCode.Unauthorized },
        { "malformed", HttpStatusCode.Unauthorized },
        { "unsigned", HttpStatusCode.Unauthorized },
        { "wrong-audience", HttpStatusCode.Unauthorized },
        { "diagnostics-alias-audience", HttpStatusCode.Unauthorized },
        { "wrong-issuer", HttpStatusCode.Unauthorized },
        { "expired", HttpStatusCode.Unauthorized },
        { "not-yet-valid", HttpStatusCode.Unauthorized },
        { "foreign-key", HttpStatusCode.Unauthorized },
        { "tampered", HttpStatusCode.Unauthorized },
        { "no-scope", HttpStatusCode.Forbidden },
        { "admin-scope-only", HttpStatusCode.Forbidden },
        { "scope-prefix", HttpStatusCode.Forbidden },
        { "scope-case", HttpStatusCode.Forbidden }
    };

    [Theory]
    [MemberData(nameof(Rejections))]
    public async Task RejectedRequestsFailClosedBeforeTheHandler(string variant, HttpStatusCode expected)
    {
        var (host, idp, reader) = Start();
        using var _ = host;
        var now = DateTime.UtcNow;
        var valid = idp.Token();
        var token = variant switch
        {
            "missing" => null,
            "malformed" => "not-a-jwt",
            "unsigned" => FakeIdentityProvider.Unsigned(),
            "wrong-audience" => idp.Token(audience: "account"),
            "diagnostics-alias-audience" => idp.Token(audience: "ocr-service-diagnostics"),
            "wrong-issuer" => idp.Token(issuer: "https://idp.test/realms/other"),
            "expired" => idp.Token(expires: now.AddSeconds(-30), notBefore: now.AddMinutes(-5)),
            "not-yet-valid" => idp.Token(notBefore: now.AddMinutes(2), expires: now.AddMinutes(5)),
            "foreign-key" => idp.Token(key: FakeIdentityProvider.NewKey()),
            "tampered" => valid[..^4] + (valid[^4] == 'A' ? "BBBB" : "AAAA"),
            "no-scope" => idp.Token(scope: null),
            "admin-scope-only" => idp.Token(scope: "ocr.admin"),
            "scope-prefix" => idp.Token(scope: "ocr.status.read.all ocr.status"),
            "scope-case" => idp.Token(scope: "OCR.STATUS.READ"),
            _ => throw new ArgumentOutOfRangeException(nameof(variant))
        };

        var response = await Get(host.CreateClient(), token);

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(0, reader.Calls);
        Assert.Empty(await response.Content.ReadAsStringAsync());
        Assert.DoesNotContain(response.Headers.WwwAuthenticate, h => (h.Parameter ?? "").Contains("error_description", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnknownKeyIdAfterRotationRefreshesMetadata()
    {
        var (host, idp, reader) = Start();
        using var _ = host;
        var client = host.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await Get(client, idp.Token())).StatusCode);
        var before = idp.Requests;
        await Task.Delay(TimeSpan.FromSeconds(1.2));

        // Standard JwtBearer semantics: the request carrying the unknown kid fails closed and requests a
        // metadata refresh; the following request validates against the refreshed key set.
        var rotated = idp.Rotate();
        var token = idp.Token(key: rotated);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(client, token)).StatusCode);
        Assert.Equal(1, reader.Calls);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        HttpStatusCode status;
        while ((status = (await Get(client, token)).StatusCode) == HttpStatusCode.Unauthorized && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(TimeSpan.FromMilliseconds(1100));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(idp.Requests > before);
        Assert.Equal(2, reader.Calls);
    }

    [Fact]
    public async Task CachedKeysKeepValidatingDuringMetadataOutage()
    {
        var (host, idp, reader) = Start();
        using var _ = host;
        var client = host.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await Get(client, idp.Token())).StatusCode);

        idp.Unavailable = true;
        Assert.Equal(HttpStatusCode.OK, (await Get(client, idp.Token())).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(client, idp.Token(key: FakeIdentityProvider.NewKey()))).StatusCode);
        Assert.Equal(2, reader.Calls);
    }

    [Fact]
    public async Task ColdMetadataOutageRejectsWithoutRunningTheHandler()
    {
        var (host, idp, reader) = Start();
        using var _ = host;
        idp.Unavailable = true;
        var response = await Get(host.CreateClient(), idp.Token());
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, reader.Calls);
    }

    [Fact]
    public async Task StorageUnavailabilityReturnsServiceUnavailableWithoutDetail()
    {
        var (host, idp, _) = Start(storageFailure: new OcrStorageException(StorageFailureKind.Unavailable));
        using var __ = host;
        var response = await Get(host.CreateClient(), idp.Token());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("OCR_STORAGE", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Host=", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HealthStaysAnonymousAndReadinessReportsUnavailableDatabase()
    {
        var (host, _, reader) = Start();
        using var __ = host;
        var client = host.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        var ready = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        var body = await ready.Content.ReadAsStringAsync();
        Assert.Equal("Unhealthy", body);
        Assert.Equal(0, reader.Calls);
    }

    [Fact]
    public async Task UnmappedRoutesRequireAuthenticationWhenDiagnosticsAreEnabled()
    {
        var (host, _, _) = Start();
        using var __ = host;
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.CreateClient().GetAsync("/ocr/jobs/not-a-guid")).StatusCode);
    }

    [Fact]
    public async Task DiagnosticsDisabledByDefaultLeavesStatusUnmapped()
    {
        var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/ocr/jobs/{Known}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
    }

    [Theory]
    [InlineData("Authentication:Authority", "")]
    [InlineData("Authentication:Authority", "http://idp.test/realms/ocr-svc6")]
    [InlineData("Authentication:Authority", "relative/realm")]
    [InlineData("Authentication:Audience", "")]
    [InlineData("Authentication:StatusScope", "")]
    [InlineData("Authentication:StatusScope", "ocr.status.read ocr.admin")]
    [InlineData("Authentication:ClockSkewSeconds", "301")]
    [InlineData("Authentication:ClockSkewSeconds", "-1")]
    [InlineData("Authentication:MetadataTimeoutSeconds", "0")]
    [InlineData("Authentication:RefreshIntervalSeconds", "0")]
    [InlineData("Authentication:AutomaticRefreshIntervalSeconds", "30")]
    [InlineData("ConnectionStrings:OcrDb", "")]
    public void InvalidDiagnosticsSettingsFailStartup(string key, string value)
    {
        var (host, _, _) = Start(settings => settings[key] = value);
        using var _ = host;
        Assert.Throws<OptionsValidationException>(() => host.CreateClient());
    }

    [Fact]
    public async Task InsecureAuthorityRequiresExplicitIsolatedOptIn()
    {
        const string insecure = "http://idp.test/realms/ocr-svc6";
        var (host, idp, reader) = Start(settings =>
        {
            settings["Authentication:Authority"] = insecure;
            settings["Authentication:AllowInsecureIsolatedAuthority"] = "true";
        });
        using var _ = host;
        var response = await Get(host.CreateClient(), idp.Token());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, reader.Calls);
    }

    /// <summary>Returns catalog-valid stored bodies so the real JobStatusQuery projection runs in the host.</summary>
    private sealed class CountingReader(Exception? failure) : IJobStatusReader
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);

        public async Task<JobStatusRecord?> ReadLatestAsync(Guid requestId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            if (failure is not null) throw failure;
            if (requestId != Known) return null;
            var contracts = new EventContracts(Path.Combine(AppContext.BaseDirectory, "contracts", "catalog"));
            using var vectors = JsonDocument.Parse(File.ReadAllText(
                Path.Combine(AppContext.BaseDirectory, "contracts", "catalog", "vectors", "events.v1.json")));
            var request = contracts.Read(vectors.RootElement[0].GetProperty("instance").GetRawText()) with
            {
                RequestId = Known.ToString(), CorrelationId = KnownStatus.CorrelationId, AttemptGeneration = KnownStatus.AttemptGeneration
            };
            var outcome = await new TransportTestProcessor(contracts, true, fail: true).ProcessAsync(request, cancellationToken);
            return new(new JobKey(Known, request.AttemptGeneration), contracts.Write(request), JobState.Completed,
                contracts.Write(outcome), KnownStatus.CreatedAt, KnownStatus.UpdatedAt);
        }
    }
}
