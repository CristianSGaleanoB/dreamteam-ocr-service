using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OcrService.Api;
using OcrService.Application.Configuration;

namespace OcrService.Api.Tests;

public sealed class AzureAdministrationTests
{
    [Theory]
    [InlineData(null, null, 401)]
    [InlineData("ocr.status.read", "paperless-django-ocr", 403)]
    [InlineData("ocr.config.manage", "ocr-svc6-acl", 403)]
    [InlineData("ocr.config.manage", "paperless-django-ocr", 200)]
    public async Task AdministrationRequiresTheExactMachineIdentityAndSeparateScope(string? scope, string? client, int expected)
    {
        using var idp = new FakeIdentityProvider();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string,string?> {
            ["AzureAdministration:Enabled"] = "true", ["Authentication:Audience"] = "ocr-service", ["Diagnostics:Enabled"] = "true" });
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options => {
            options.Authority = FakeIdentityProvider.Authority; options.Audience = "ocr-service";
            options.BackchannelHttpHandler = idp; options.MapInboundClaims = false;
        });
        builder.Services.AddSingleton<IAzureConfigurationAdministration, MemoryStore>();
        builder.Services.AddAzureAdministration(builder.Configuration);
        await using var app = builder.Build();
        app.UseAuthentication(); app.UseAuthorization(); app.MapAzureAdministration();
        await app.StartAsync();
        using var http = app.GetTestClient(); http.BaseAddress = new("https://ocr.test");
        http.DefaultRequestHeaders.Add("X-Correlation-ID", Guid.NewGuid().ToString());
        if (scope is not null) http.DefaultRequestHeaders.Authorization = new("Bearer", idp.Token(scope, client: client!));
        using var response = await http.GetAsync("/admin/azure");
        Assert.Equal(expected, (int)response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString() ?? (expected == 200 ? "" : "no-store"));
        using var update = await http.PutAsJsonAsync("/admin/azure", new { operation_id = Guid.NewGuid(), expected_revision = 0,
                endpoint = "https://synthetic.cognitiveservices.azure.com/", api_key = "synthetic-key", authorized = false });
        Assert.Equal(expected, (int)update.StatusCode);
        if (expected == 200)
        {
            Assert.DoesNotContain("synthetic-key", await update.Content.ReadAsStringAsync());
            using var insecure = await http.GetAsync("http://ocr.test/admin/azure");
            Assert.Equal(HttpStatusCode.BadRequest, insecure.StatusCode);
        }
        await app.StopAsync();
    }

    private sealed class MemoryStore : IAzureConfigurationAdministration
    {
        public Task<AzureConfigurationStatus> ReadAsync(CancellationToken ct) => Task.FromResult(new AzureConfigurationStatus(0, false, false, null, "", []));
        public Task<AzureConfigurationStatus> UpdateAsync(AzureConfigurationUpdate update, string actor, Guid correlation, CancellationToken ct) =>
            Task.FromResult(new AzureConfigurationStatus(1, true, update.Authorized, new string('a', 64), update.Endpoint, []));
    }
}
