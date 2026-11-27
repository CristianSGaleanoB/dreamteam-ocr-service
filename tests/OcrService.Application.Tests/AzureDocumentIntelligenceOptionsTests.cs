using OcrService.Application.Configuration;

namespace OcrService.Application.Tests;

public sealed class AzureDocumentIntelligenceOptionsTests
{
    private static AzureDocumentIntelligenceOptions Options() => new()
    {
        Endpoint = "https://synthetic-resource.example.test/", AllowedEndpointHosts = ["synthetic-resource.example.test"],
        ResourceAlias = "synthetic-resource", ApiKeyFile = Path.Combine(Path.GetTempPath(), "synthetic-key"), SubmissionTimeoutSeconds = 10,
        RequestTimeoutSeconds = 10
    };

    [Fact]
    public void ValidExplicitConfigurationIsAcceptedWithoutReadingAFileOrCallingAService()
    {
        var options = Options();
        Assert.True(options.IsValid());
        Assert.Equal("prebuilt-read", options.ModelId);
        Assert.Equal("2024-11-30", options.ApiVersion);
        Assert.Equal("api-key", options.AuthenticationMode);
        Assert.False(new AzureDocumentIntelligenceOptions().IsValid());
    }

    [Theory]
    [InlineData("http://synthetic-resource.example.test/")]
    [InlineData("https://unapproved.example.test/")]
    [InlineData("https://user:password@synthetic-resource.example.test/")]
    [InlineData("https://@synthetic-resource.example.test/")]
    [InlineData("https://synthetic-resource.example.test/path")]
    [InlineData("https://synthetic-resource.example.test/?key=dummy")]
    [InlineData("https://synthetic-resource.example.test/#fragment")]
    [InlineData("https://synthetic-resource.example.test:8443/")]
    [InlineData("relative")]
    [InlineData("")]
    [InlineData(null)]
    public void EndpointMustBeAnExplicitApprovedHttpsOrigin(string? endpoint)
    {
        var options = Options(); options.Endpoint = endpoint!;
        Assert.False(options.IsValid());
    }

    [Fact]
    public void IpLiteralsWildcardsAndEmptyAllowlistsAreRejected()
    {
        var options = Options(); options.Endpoint = "https://127.0.0.1/";
        options.AllowedEndpointHosts = ["127.0.0.1"];
        Assert.False(options.IsValid());
        options = Options(); options.AllowedEndpointHosts = ["*.example.test"];
        Assert.False(options.IsValid());
        options.AllowedEndpointHosts = [];
        Assert.False(options.IsValid());
        options.AllowedEndpointHosts = null!;
        Assert.False(options.IsValid());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(121)]
    public void IoTimeoutsMustBeFinitePositiveAndWithinExecutionLifetime(double value)
    {
        var options = Options(); options.RequestTimeoutSeconds = value;
        Assert.False(options.IsValid());
        options = Options(); options.SubmissionTimeoutSeconds = value;
        Assert.False(options.IsValid());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(3601)]
    public void ExecutionLifetimeCannotExceedExistingContract(double value)
    {
        var options = Options(); options.MaximumExecutionSeconds = value;
        Assert.False(options.IsValid());
    }

    [Theory]
    [InlineData("other-model", "2024-11-30", "api-key")]
    [InlineData("prebuilt-read", "preview", "api-key")]
    [InlineData("prebuilt-read", "2024-11-30", "default-chain")]
    [InlineData("prebuilt-read", "2024-11-30", "managed-identity")]
    public void UnsupportedModelsApiVersionsAndUnimplementedCredentialModesFailExplicitly(string model, string version, string mode)
    {
        var options = Options(); options.ModelId = model; options.ApiVersion = version; options.AuthenticationMode = mode;
        Assert.False(options.IsValid());
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("relative-key")]
    public void SecretFileMustBeAnExplicitAbsolutePath(string? path)
    {
        var options = Options(); options.ApiKeyFile = path!;
        Assert.False(options.IsValid());
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("contains whitespace")]
    [InlineData("https://an-endpoint/")]
    public void ResourceAliasIsAnOpaqueNonemptyIdentifier(string? alias)
    {
        var options = Options(); options.ResourceAlias = alias!;
        Assert.False(options.IsValid());
    }
}
