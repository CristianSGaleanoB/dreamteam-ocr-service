using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Hosting;

namespace OcrService.Api.Tests;

public class HealthEndpointTests(EngineWebApplicationFactory factory)
    : IClassFixture<EngineWebApplicationFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task HealthEndpointReturnsOk()
    {
        var response = await _client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task OpenApiDocumentIsAvailableInDevelopment()
    {
        var response = await _client.GetAsync("/openapi/v1.json");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("Engine:DeadlineSeconds", "0")]
    [InlineData("Engine:Executable", "/missing-ocr-binary")]
    [InlineData("Engine:MaximumConcurrency", "0")]
    [InlineData("Engine:ManifestSha256", "invalid")]
    [InlineData("Engine:MaximumPdfBytes", "0")]
    public void InvalidEngineSettingsFailStartup(string key, string value)
    {
        using var invalid = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?> { [key] = value })));
        Assert.Throws<OptionsValidationException>(() => invalid.CreateClient());
    }

    [Fact]
    public void TamperedCanonicalCatalogPreventsHostStartup()
    {
        var root = Directory.CreateTempSubdirectory("svc2-api-catalog-").FullName;
        try
        {
            var source = Path.Combine(AppContext.BaseDirectory, "contracts");
            var manifest = Path.Combine(source, "manifest.sha256");
            File.Copy(manifest, Path.Combine(root, "manifest.sha256"));
            foreach (var line in File.ReadAllLines(manifest))
            {
                var relative = line.Split("  ", StringSplitOptions.None)[1];
                var target = Path.Combine(root, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(Path.Combine(source, relative), target);
            }
            File.AppendAllText(Path.Combine(root, "catalog", "g5.v2.schema.json"), " ");
            using var invalid = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Engine:ContractsRoot"] = root })));
            Assert.Throws<OptionsValidationException>(() => invalid.CreateClient());
        }
        finally { Directory.Delete(root, true); }
    }
}
