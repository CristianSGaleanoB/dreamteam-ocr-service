using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OcrService.Application.Configuration;
using OcrService.Application.Providers;
using OcrService.Infrastructure.Messaging;
using OcrService.Infrastructure.Engines.AzureDocumentIntelligence;
using OcrService.Infrastructure.Providers;

namespace OcrService.Api.Tests;

public sealed class ProviderCompositionTests
{
    private static readonly OcrProviderPolicy Local = new("local", 1, new string('a', 64), new string('a', 64));
    private static readonly OcrProviderPolicy Azure = new("azure-document-intelligence", 1, new string('b', 64), new string('b', 64));

    [Fact]
    public void DirectNet10BindingAppendsConfiguredProvidersToInitializedArray()
    {
        Assert.Equal(10, typeof(ConfigurationBinder).Assembly.GetName().Version!.Major);
        var options = Configuration("azure-document-intelligence", true)
            .GetSection(OcrProviderOptions.SectionName).Get<OcrProviderOptions>()!;
        Assert.Equal(["local", "local", "azure-document-intelligence"], options.AllowedProviders);
        Assert.Throws<ArgumentException>(() => new OcrProviderResolver(options, [Local, Azure]));
    }

    [Theory]
    [InlineData(null, false, false)]
    [InlineData("local", false, false)]
    [InlineData("local", false, true)]
    [InlineData("local", true, true)]
    [InlineData(null, true, true)]
    [InlineData("azure-document-intelligence", true, true)]
    public void MessagingCompositionResolvesConfiguredProviders(string? selected, bool cloudEnabled, bool combined)
    {
        var configuration = selected is null && !cloudEnabled && !combined
            ? new ConfigurationBuilder().AddInMemoryCollection().Build()
            : Configuration(selected, cloudEnabled, combined);
        var services = MessagingComposition(configuration);
        using var provider = services.BuildServiceProvider();
        var resolver = provider.GetRequiredService<OcrProviderResolver>();
        Assert.Equal(Local, resolver.ResolveNewRequest(Local.ManifestDigest).Policy);
        Assert.Equal(Local, resolver.ResolveAcceptedRequest(Local).Policy);
        if (cloudEnabled)
        {
            Assert.Equal(Azure, resolver.ResolveNewRequest(Azure.ManifestDigest).Policy);
            Assert.Equal(Azure, resolver.ResolveAcceptedRequest(Azure).Policy);
        }
        else
            Assert.Throws<InvalidOperationException>(() => resolver.ResolveNewRequest(Azure.ManifestDigest));
    }

    [Theory]
    [InlineData("local")]
    [InlineData("azure-document-intelligence")]
    public void PausedCloudSubmissionsDoNotDisableProviderComposition(string selected)
    {
        var configuration = Configuration(selected, true);
        configuration["CloudExecution:SubmissionPaused"] = "true";
        var services = MessagingComposition(configuration);
        using var provider = services.BuildServiceProvider();
        Assert.True(configuration.GetSection(CloudExecutionOptions.SectionName).Get<CloudExecutionOptions>()!.SubmissionPaused);
        var resolver = provider.GetRequiredService<OcrProviderResolver>();
        Assert.Equal(Local, resolver.ResolveNewRequest(Local.ManifestDigest).Policy);
        Assert.Equal(Azure, resolver.ResolveNewRequest(Azure.ManifestDigest).Policy);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("azure-document-intelligence")]
    public void CloudRecoveryIsRegisteredIndependentlyOfNewRequestSelection(string selected)
    {
        var services = new ServiceCollection();
        services.AddCloudProvider(Configuration(selected, true));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IProviderExecution));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IProviderExecutionStore));
    }

    [Fact]
    public void LocalOnlyCompositionNeedsNoAzureConfiguration()
    {
        var services = new ServiceCollection();
        services.AddCloudProvider(Configuration("local", false));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IProviderExecution));
    }

    [Fact]
    public void AzureSelectionWithoutExplicitAvailabilityFailsClosed()
    {
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddCloudProvider(
            Configuration("azure-document-intelligence", false)));
    }

    [Theory]
    [InlineData("local", "local")]
    [InlineData("azure-document-intelligence", "azure-document-intelligence")]
    [InlineData("local", "unknown")]
    [InlineData("local", "")]
    [InlineData("local", null)]
    public void InvalidAllowlistsAreRejectedByBothCompositionPaths(string first, string? second)
    {
        var configuration = Configuration("local", false);
        configuration["Ocr:AllowedProviders:0"] = first;
        configuration["Ocr:AllowedProviders:1"] = second;
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddCloudProvider(configuration));
        using var provider = MessagingComposition(configuration, registerCloudProvider: false).BuildServiceProvider();
        Assert.Throws<ArgumentException>(() => provider.GetRequiredService<OcrProviderResolver>());
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("")]
    [InlineData(null)]
    public void InvalidDefaultProviderIsRejectedByBothCompositionPaths(string? selected)
    {
        var configuration = Configuration("local", false);
        configuration["Ocr:Provider"] = selected;
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddCloudProvider(configuration));
        using var provider = MessagingComposition(configuration, registerCloudProvider: false).BuildServiceProvider();
        Assert.Throws<ArgumentException>(() => provider.GetRequiredService<OcrProviderResolver>());
    }

    [Fact]
    public void ExplicitNullAllowlistDoesNotRestoreLocalDefaults()
    {
        using var json = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("""{"Ocr":{"AllowedProviders":null}}"""));
        var configuration = new ConfigurationBuilder().AddJsonStream(json).AddInMemoryCollection().Build();
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddCloudProvider(configuration));
        using var provider = MessagingComposition(configuration, registerCloudProvider: false).BuildServiceProvider();
        Assert.Throws<ArgumentException>(() => provider.GetRequiredService<OcrProviderResolver>());
    }

    [Fact]
    public void EmptyAllowlistCannotEnableTheConfiguredDefault()
    {
        using var json = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("""{"Ocr":{"AllowedProviders":[]}}"""));
        var configuration = new ConfigurationBuilder().AddJsonStream(json).AddInMemoryCollection().Build();
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddCloudProvider(configuration));
        using var provider = MessagingComposition(configuration, registerCloudProvider: false).BuildServiceProvider();
        var resolver = provider.GetRequiredService<OcrProviderResolver>();
        Assert.Throws<InvalidOperationException>(() => resolver.ResolveNewRequest(Local.ManifestDigest));
        Assert.False(resolver.ResolveAcceptedRequest(Local).IsExecutable);
    }

    [Fact]
    public void CloudCapabilityRequiresAzureAllowlistMembership()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ocr:CloudEnabled"] = "true", ["Ocr:AllowedProviders:0"] = "local"
        }).Build();
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddCloudProvider(configuration));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("invalid")]
    public void MissingOrInvalidRequiredAzureConfigurationRemainsRejected(string? endpoint)
    {
        var configuration = Configuration("local", true);
        if (endpoint is not null) configuration["AzureDocumentIntelligence:Endpoint"] = endpoint;
        var services = new ServiceCollection();
        services.AddCloudProvider(configuration);
        using var provider = services.BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<AzureDocumentIntelligenceOptions>>().Value);
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<CloudManifest>());
    }

    [Fact]
    public void MalformedCloudEnablementFailsBinding()
    {
        var configuration = Configuration("local", false);
        configuration["Ocr:CloudEnabled"] = "invalid";
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddCloudProvider(configuration));
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddOcrMessaging(configuration));
    }

    [Fact]
    public void RuntimeAdministrationComposesWithoutAzureCredentialsOrStaticPolicy()
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Linux key-ring fixture required.");
        var root = Directory.CreateTempSubdirectory("azure-runtime-di-").FullName;
        File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var configuration = Configuration("local", false);
            configuration["AzureAdministration:Enabled"] = "true";
            configuration["AzureAdministration:KeyRingPath"] = root;
            configuration["ConnectionStrings:OcrDb"] = "Host=127.0.0.1;Port=1;Database=synthetic;Username=synthetic;SSL Mode=VerifyFull";
            configuration["Database:RuntimeRole"] = "synthetic";
            configuration["AzureDocumentIntelligence:SubmissionTimeoutSeconds"] = "15";
            configuration["AzureDocumentIntelligence:RequestTimeoutSeconds"] = "15";
            configuration["DocumentProcessing:MaximumInputBytes"] = "1024";
            configuration["DocumentProcessing:MaximumTextBytes"] = "1024";
            configuration["DocumentProcessing:ContractsRoot"] = Path.Combine(AppContext.BaseDirectory, "contracts");
            configuration["DocumentProcessing:ScratchRoot"] = root;
            configuration["DocumentProcessing:TikaEndpoint"] = "https://synthetic.test/tika/";
            configuration["DocumentProcessing:GotenbergEndpoint"] = "https://synthetic.test/gotenberg/";
            foreach (var utility in new[] { "PythonExecutable", "ProcessSessionExecutable", "PdfValidationExecutable",
                "PdfTextExecutable", "PdfRasterExecutable", "ExtractionScript", "ImagePreparationScript", "PdfAssemblyScript" })
                configuration["DocumentProcessing:" + utility] = "/bin/true";
            var services = MessagingComposition(configuration);
            services.AddLogging(); services.AddSingleton<IConfiguration>(configuration);
            services.Configure<EngineOptions>(options => options.ContractsRoot = Path.Combine(AppContext.BaseDirectory, "contracts"));
            using var provider = services.BuildServiceProvider();
            Assert.IsType<RuntimeAzureConfiguration>(provider.GetRequiredService<OcrService.Application.Configuration.IAzureConfigurationAdministration>());
            Assert.IsType<RuntimeAzureExecution>(provider.GetRequiredService<IProviderExecution>());
            Assert.NotNull(provider.GetRequiredService<IProviderExecutionStore>());
            Assert.Null(provider.GetService<CloudManifest>());
            Assert.Null(provider.GetService<AzureDocumentClient>());
        }
        finally { Directory.Delete(root, true); }
    }

    private static IConfiguration Configuration(string? selected, bool enabled, bool combined = true)
    {
        var values = new Dictionary<string, string?>
        {
            ["Ocr:CloudEnabled"] = enabled.ToString(), ["Ocr:AllowedProviders:0"] = "local"
        };
        if (selected is not null) values["Ocr:Provider"] = selected;
        if (combined) values["Ocr:AllowedProviders:1"] = "azure-document-intelligence";
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static ServiceCollection MessagingComposition(IConfiguration configuration, bool registerCloudProvider = true)
    {
        configuration["G5:Enabled"] = "true";
        configuration["Broker:Enabled"] = "true";
        configuration["Trust:Enabled"] = "true";
        configuration["Artifacts:Enabled"] = "true";
        var services = new ServiceCollection();
        if (registerCloudProvider) services.AddCloudProvider(configuration);
        services.Configure<EngineOptions>(options => options.ManifestSha256 = Local.ManifestDigest);
        services.AddOcrMessaging(configuration);
        services.AddSingleton(new ProviderExecutionBinding(Azure, "synthetic", "prebuilt-read", "2024-11-30"));
        return services;
    }
}
