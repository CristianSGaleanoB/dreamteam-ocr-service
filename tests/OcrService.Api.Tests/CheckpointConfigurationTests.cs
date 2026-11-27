using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using OcrService.Application.Configuration;
using OcrService.Infrastructure.Persistence;
using OcrService.Infrastructure.Providers;

namespace OcrService.Api.Tests;

public sealed class CheckpointConfigurationTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("checkpoint-options-").FullName;

    public CheckpointConfigurationTests()
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Linux runtime fixture required.");
        File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Fact]
    public void MissingSectionGetReturnsNullWhileOptionsBindingRetainsDefaults()
    {
        var configuration = new ConfigurationBuilder().Build();
        Assert.Null(configuration.GetSection(CheckpointStorageOptions.SectionName).Get<CheckpointStorageOptions>());
        Assert.Null(configuration.GetSection(CloudExecutionOptions.SectionName).Get<CloudExecutionOptions>());
        var services = new ServiceCollection();
        services.AddOptions<CheckpointStorageOptions>().Bind(configuration.GetSection(CheckpointStorageOptions.SectionName));
        using var provider = services.BuildServiceProvider();
        Assert.Equal(new CheckpointStorageOptions(), provider.GetRequiredService<IOptions<CheckpointStorageOptions>>().Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StandaloneDockerLocalStartupAcceptsMissingSectionsWithoutAzureCredentials(bool explicitExecution)
    {
        var configuration = Configuration();
        if (explicitExecution) configuration["CloudExecution:ReservationBytes"] = "67108864";
        Assert.False(configuration.GetSection(CheckpointStorageOptions.SectionName).Exists());
        Assert.Null(configuration["AzureDocumentIntelligence:Endpoint"]);
        Assert.Null(configuration["AzureDocumentIntelligence:ApiKeyFile"]);
        using var provider = Runtime(configuration).BuildServiceProvider();
        provider.GetRequiredService<IStartupValidator>().Validate();
        Assert.False(ProviderServices.IsCloud(configuration));
        Assert.Equal(67_108_864, provider.GetRequiredService<IOptions<CloudExecutionOptions>>().Value.ReservationBytes);
        Assert.Equal(new CheckpointStorageOptions(), provider.GetRequiredService<IOptions<CheckpointStorageOptions>>().Value);
    }

    [Fact]
    public void PartialOverridesRetainOtherDefaults()
    {
        var configuration = Configuration();
        configuration["CheckpointStorage:TerminalRetentionSeconds"] = "172800";
        configuration["CloudExecution:MaximumStatusCalls"] = "60";
        using var provider = Runtime(configuration).BuildServiceProvider();
        provider.GetRequiredService<IStartupValidator>().Validate();
        Assert.Equal(new CheckpointStorageOptions { TerminalRetentionSeconds = 172_800 },
            provider.GetRequiredService<IOptions<CheckpointStorageOptions>>().Value);
        Assert.Equal(60, provider.GetRequiredService<IOptions<CloudExecutionOptions>>().Value.MaximumStatusCalls);
    }

    [Fact]
    public void ExplicitExactEnvelopeCapacityIsAccepted()
    {
        var configuration = Configuration();
        configuration["CloudExecution:ReservationBytes"] = "44171264";
        configuration["CheckpointStorage:MaximumBytesPerExecution"] = "44171264";
        configuration["CheckpointStorage:MaximumRetainedBytes"] = "88342528";
        configuration["CheckpointStorage:MaximumPayloadBytes"] = "20971520";
        configuration["CheckpointStorage:TerminalRetentionSeconds"] = "3600";
        using var provider = Runtime(configuration).BuildServiceProvider();
        provider.GetRequiredService<IStartupValidator>().Validate();
        Assert.Equal(44_171_264, provider.GetRequiredService<IOptions<CloudExecutionOptions>>().Value.ReservationBytes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("172800")]
    public void ApiAndMigratorUseIdenticalEffectiveCheckpointOptions(string? retention)
    {
        var configuration = Configuration();
        if (retention is not null) configuration["CheckpointStorage:TerminalRetentionSeconds"] = retention;
        using var api = Runtime(configuration).BuildServiceProvider();
        var migratorServices = new ServiceCollection();
        migratorServices.AddCheckpointStorageOptions(configuration);
        using var migrator = migratorServices.BuildServiceProvider();
        api.GetRequiredService<IStartupValidator>().Validate();
        migrator.GetRequiredService<IStartupValidator>().Validate();
        Assert.Equal(migrator.GetRequiredService<IOptions<CheckpointStorageOptions>>().Value,
            api.GetRequiredService<IOptions<CheckpointStorageOptions>>().Value);
    }

    [Fact]
    public void CrossValidationUsesTheOptionsResolvedByRuntimeConsumers()
    {
        var services = Runtime(Configuration());
        services.AddSingleton<IOptions<CheckpointStorageOptions>>(Options.Create(
            new CheckpointStorageOptions { MaximumPayloadBytes = 1 }));
        using var provider = services.BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<CloudExecutionOptions>>().Value);
    }

    [Theory]
    [InlineData("CloudExecution:ReservationBytes", "44171263")]
    [InlineData("CloudExecution:ReservationBytes", "67108865")]
    [InlineData("CheckpointStorage:MaximumPayloadBytes", "20971519")]
    [InlineData("CheckpointStorage:MaximumPayloadBytes", "67108865")]
    [InlineData("CheckpointStorage:MaximumBytesPerExecution", "0")]
    [InlineData("CheckpointStorage:MaximumBytesPerExecution", "1073741825")]
    [InlineData("CheckpointStorage:MaximumRetainedBytes", "67108863")]
    [InlineData("CheckpointStorage:MaximumRetainedBytes", "0")]
    [InlineData("CheckpointStorage:TerminalRetentionSeconds", "0")]
    public void InvalidCapacitiesFailAtStartup(string key, string value)
    {
        var configuration = Configuration();
        configuration[key] = value;
        using var provider = Runtime(configuration).BuildServiceProvider();
        var error = Record.Exception(() => provider.GetRequiredService<IStartupValidator>().Validate());
        Assert.NotNull(error);
        var failures = error is AggregateException aggregate ? aggregate.Flatten().InnerExceptions.ToArray() : [error];
        Assert.All(failures, failure => Assert.IsType<OptionsValidationException>(failure));
        if (key.StartsWith("CheckpointStorage:", StringComparison.Ordinal))
        {
            var migratorServices = new ServiceCollection();
            migratorServices.AddCheckpointStorageOptions(configuration);
            using var migrator = migratorServices.BuildServiceProvider();
            if (key == "CheckpointStorage:MaximumPayloadBytes" && value == "20971519")
                migrator.GetRequiredService<IStartupValidator>().Validate();
            else
                Assert.Throws<OptionsValidationException>(() => migrator.GetRequiredService<IStartupValidator>().Validate());
        }
    }

    private IConfiguration Configuration()
    {
        var values = new Dictionary<string, string?>
        {
            ["AzureAdministration:Enabled"] = "true",
            ["AzureAdministration:KeyRingPath"] = root,
            ["AzureDocumentIntelligence:SubmissionTimeoutSeconds"] = "15",
            ["AzureDocumentIntelligence:RequestTimeoutSeconds"] = "15",
            ["AzureDocumentIntelligence:MaximumExecutionSeconds"] = "120",
            ["DocumentProcessing:MaximumInputBytes"] = "20971520",
            ["DocumentProcessing:MaximumTextBytes"] = "2097152",
            ["DocumentProcessing:ScratchRoot"] = root,
            ["DocumentProcessing:TikaEndpoint"] = "https://synthetic.test/tika/",
            ["DocumentProcessing:GotenbergEndpoint"] = "https://synthetic.test/gotenberg/"
        };
        foreach (var utility in new[] { "PythonExecutable", "ProcessSessionExecutable", "PdfValidationExecutable",
            "PdfTextExecutable", "PdfRasterExecutable", "ExtractionScript", "ImagePreparationScript", "PdfAssemblyScript" })
            values["DocumentProcessing:" + utility] = "/bin/true";
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static ServiceCollection Runtime(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCloudProvider(configuration);
        return services;
    }

    public void Dispose() => Directory.Delete(root, true);
}