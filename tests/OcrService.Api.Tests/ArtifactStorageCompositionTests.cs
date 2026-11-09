using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OcrService.Application.Artifacts;

namespace OcrService.Api.Tests;

// I4: the artifact volume is opt-in, validated at startup and visible to readiness only when enabled.
public sealed class ArtifactStorageCompositionTests(EngineWebApplicationFactory factory)
    : IClassFixture<EngineWebApplicationFactory>
{
    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> With(params (string Key, string Value)[] settings) =>
        factory.WithWebHostBuilder(builder =>
        {
            // Host settings are visible to Program's eager Artifacts:Enabled read; app-configuration callbacks are not.
            foreach (var (key, value) in settings) builder.UseSetting(key, value);
        });

    [Fact]
    public void Artifact_store_is_not_registered_by_default()
    {
        Assert.Null(factory.Services.GetService<IArtifactStore>());
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative/root")]
    [InlineData("/definitely/missing/i4-root")]
    public void Invalid_enabled_artifact_root_fails_startup(string root)
    {
        using var invalid = With(("Artifacts:Enabled", "true"), ("Artifacts:Root", root));
        Assert.Throws<OptionsValidationException>(() => invalid.CreateClient());
    }

    [Fact]
    public async Task Enabled_store_resolves_and_readiness_tracks_the_volume()
    {
        var root = Directory.CreateTempSubdirectory("i4-api-").FullName;
        try
        {
            using var enabled = With(("Artifacts:Enabled", "true"), ("Artifacts:Root", root));
            var client = enabled.CreateClient();
            Assert.NotNull(enabled.Services.GetService<IArtifactStore>());
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);

            Directory.Delete(root);
            var response = await client.GetAsync("/health/ready");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.DoesNotContain(root, await response.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
