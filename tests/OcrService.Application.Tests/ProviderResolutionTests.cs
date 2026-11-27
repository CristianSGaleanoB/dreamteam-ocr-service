using OcrService.Application.Configuration;
using OcrService.Application.Providers;

namespace OcrService.Application.Tests;

public sealed class ProviderResolutionTests
{
    private static readonly OcrProviderPolicy Local = new("local", 1, new string('a', 64), new string('b', 64));
    private static readonly OcrProviderPolicy Azure = new("azure-document-intelligence", 1, new string('c', 64), new string('d', 64));

    private static OcrProviderOptions CloudOptions() => new()
    {
        Provider = OcrProviderPolicy.AzureDocumentIntelligence,
        CloudEnabled = true,
        AllowedProviders = [OcrProviderPolicy.Local, OcrProviderPolicy.AzureDocumentIntelligence]
    };

    private static OcrProviderResolver Resolver(OcrProviderOptions? options = null) =>
        new(options ?? new(), [Local, Azure]);

    [Fact]
    public void DefaultsSelectLocalWithoutCloudConfiguration()
    {
        var options = new OcrProviderOptions();
        Assert.Equal("local", options.Provider);
        Assert.False(options.CloudEnabled);
        Assert.Equal(["local"], options.AllowedProviders);
        var selection = Resolver(options).ResolveNewRequest(Local.ManifestDigest);
        Assert.Equal(Local, selection.Policy);
        Assert.True(selection.IsExecutable);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void NewCloudWorkRequiresEnablementAndAllowlist(bool enabled, bool allowed)
    {
        var options = CloudOptions();
        options.CloudEnabled = enabled;
        options.AllowedProviders = allowed ? ["local", "azure-document-intelligence"] : ["local"];
        if (!enabled || !allowed)
        {
            Assert.Throws<InvalidOperationException>(() => Resolver(options).ResolveNewRequest(Azure.ManifestDigest));
            return;
        }
        var result = Resolver(options).ResolveNewRequest(Azure.ManifestDigest);
        Assert.Equal(Azure, result.Policy);
        Assert.True(result.IsExecutable);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("azure-document-intelligence")]
    public void AcceptedBindingsSurviveChangesToNewRequestDefaults(string provider)
    {
        var options = CloudOptions();
        options.Provider = provider;
        var resolver = Resolver(options);
        Assert.Equal(Local, resolver.ResolveAcceptedRequest(Local).Policy);
        Assert.Equal(Azure, resolver.ResolveAcceptedRequest(Azure).Policy);
    }

    [Fact]
    public void DisablingCloudChangesAvailabilityWithoutChangingAcceptedIdentity()
    {
        var result = Resolver().ResolveAcceptedRequest(Azure);
        Assert.Equal(Azure, result.Policy);
        Assert.False(result.IsExecutable);
        Assert.Equal(OcrProviderAvailability.NotAllowed, result.Availability);
        var options = CloudOptions();
        options.CloudEnabled = false;
        result = Resolver(options).ResolveAcceptedRequest(Azure);
        Assert.Equal(Azure, result.Policy);
        Assert.Equal(OcrProviderAvailability.CloudDisabled, result.Availability);
    }

    [Fact]
    public void RemovingLocalFromAllowlistDoesNotRebindOldLocalWork()
    {
        var options = CloudOptions();
        options.AllowedProviders = ["azure-document-intelligence"];
        var result = Resolver(options).ResolveAcceptedRequest(Local);
        Assert.Equal(Local, result.Policy);
        Assert.False(result.IsExecutable);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("azure-document-intelligence")]
    public void OneResolverSelectsBothAvailableProvidersPerRequest(string selected)
    {
        Assert.Throws<InvalidOperationException>(() => Resolver().ResolveNewRequest(Azure.ManifestDigest));
        var options = CloudOptions();
        options.Provider = selected;
        var resolver = Resolver(options);
        Assert.Equal(Local, resolver.ResolveNewRequest(Local.ManifestDigest).Policy);
        Assert.Equal(Azure, resolver.ResolveNewRequest(Azure.ManifestDigest).Policy);
        Assert.Equal(Local, resolver.ResolveNewRequest(Local.ManifestDigest).Policy);
        Assert.Equal(Azure, resolver.ResolveAcceptedRequest(Azure).Policy);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("LOCAL")]
    [InlineData(" local")]
    [InlineData("azure")]
    public void InvalidConfiguredProvidersAreRejected(string? provider)
    {
        var options = new OcrProviderOptions { Provider = provider! };
        Assert.Throws<ArgumentException>(() => Resolver(options));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("")]
    [InlineData("LOCAL")]
    [InlineData(null)]
    public void InvalidAllowlistEntriesAreRejected(string? provider)
    {
        var options = new OcrProviderOptions { AllowedProviders = [provider!] };
        Assert.Throws<ArgumentException>(() => Resolver(options));
    }

    [Fact]
    public void NullOrDuplicateAllowlistIsNotSilentlyIgnored()
    {
        Assert.Throws<ArgumentException>(() => Resolver(new() { AllowedProviders = null! }));
        Assert.Throws<ArgumentException>(() => Resolver(new() { AllowedProviders = ["local", "local"] }));
    }

    [Fact]
    public void EmptyAllowlistDisablesExecutionWithoutDroppingAcceptedSelection()
    {
        var resolver = Resolver(new() { AllowedProviders = [] });
        Assert.Throws<InvalidOperationException>(() => resolver.ResolveNewRequest(Local.ManifestDigest));
        Assert.Equal(Local, resolver.ResolveAcceptedRequest(Local).Policy);
        Assert.False(resolver.ResolveAcceptedRequest(Local).IsExecutable);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("bad")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee")]
    public void UnknownOrMalformedPolicyDigestsAreRejected(string? digest) =>
        Assert.Throws<InvalidOperationException>(() => Resolver().ResolveNewRequest(digest!));

    [Fact]
    public void UnknownAcceptedPolicyIsNeverResolvedThroughCurrentDefaults()
    {
        var unknown = new OcrProviderPolicy("local", 1, new string('e', 64), Local.EngineManifestDigest);
        Assert.Throws<InvalidOperationException>(() => Resolver().ResolveAcceptedRequest(unknown));
        Assert.Throws<ArgumentNullException>(() => Resolver().ResolveAcceptedRequest(null!));
    }

    [Theory]
    [InlineData("local", 2, 'b')]
    [InlineData("local", 1, 'e')]
    [InlineData("azure-document-intelligence", 1, 'b')]
    public void AcceptedPolicyMustMatchEveryRegisteredBindingField(string provider, int revision, char engine)
    {
        var conflicting = new OcrProviderPolicy(provider, revision, Local.ManifestDigest, new string(engine, 64));
        Assert.Throws<InvalidOperationException>(() => Resolver().ResolveAcceptedRequest(conflicting));
    }

    [Fact]
    public void RegistryRejectsDuplicateOrConflictingManifestIdentities()
    {
        Assert.Throws<ArgumentException>(() => new OcrProviderResolver(new(), [Local, Local]));
        var conflict = new OcrProviderPolicy("azure-document-intelligence", 1, Local.ManifestDigest, Azure.EngineManifestDigest);
        Assert.Throws<ArgumentException>(() => new OcrProviderResolver(new(), [Local, conflict]));
    }

    [Fact]
    public void KnownFrozenLocalBindingsRemainRegisteredSeparately()
    {
        var older = new OcrProviderPolicy("local", 1, new string('e', 64), new string('f', 64));
        var resolver = new OcrProviderResolver(CloudOptions(), [Local, Azure, older]);
        Assert.Equal(older, resolver.ResolveAcceptedRequest(older).Policy);
        Assert.Equal(Local, resolver.ResolveAcceptedRequest(Local).Policy);
    }

    [Fact]
    public void ResolutionSnapshotsOptionsAndRegistryRatherThanHotReloadingAcceptedIntent()
    {
        var options = CloudOptions();
        OcrProviderPolicy[] registry = [Local, Azure];
        var resolver = new OcrProviderResolver(options, registry);
        options.Provider = "local";
        options.CloudEnabled = false;
        options.AllowedProviders[1] = "unknown";
        registry[1] = Local;
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(Azure, resolver.ResolveNewRequest(Azure.ManifestDigest).Policy);
            Assert.True(resolver.ResolveAcceptedRequest(Azure).IsExecutable);
        }
    }

    [Theory]
    [InlineData("unknown", 1)]
    [InlineData("local", 0)]
    [InlineData("local", -1)]
    public void PolicyIdentityMustBeKnownAndVersioned(string provider, int revision) =>
        Assert.ThrowsAny<ArgumentException>(() => new OcrProviderPolicy(provider, revision, Local.ManifestDigest, Local.EngineManifestDigest));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("bad")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void PolicyDigestsUseExistingLowercaseSha256Semantics(string? digest)
    {
        Assert.Throws<ArgumentException>(() => new OcrProviderPolicy("local", 1, digest!, Local.EngineManifestDigest));
        Assert.Throws<ArgumentException>(() => new OcrProviderPolicy("local", 1, Local.ManifestDigest, digest!));
    }

    [Fact]
    public void ResolverRejectsNullConfigurationAndRegistryEntries()
    {
        Assert.Throws<ArgumentNullException>(() => new OcrProviderResolver(null!, [Local]));
        Assert.Throws<ArgumentNullException>(() => new OcrProviderResolver(new(), null!));
        Assert.Throws<ArgumentException>(() => new OcrProviderResolver(new(), [null!]));
    }
}
