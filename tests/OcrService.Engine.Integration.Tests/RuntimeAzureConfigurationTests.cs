using System.Text.Json;
using System.Security.Cryptography;
using OcrService.Infrastructure.Engines.AzureDocumentIntelligence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;
using OcrService.Application.Configuration;
using OcrService.Application.Providers;
using OcrService.Infrastructure.Persistence;
using OcrService.Infrastructure.Providers;

namespace OcrService.Engine.Integration.Tests;

[Trait("Category", "ProviderPersistence")]
public sealed class RuntimeAzureConfigurationTests : IAsyncLifetime
{
    private readonly string root = Directory.CreateTempSubdirectory("azure-configuration-test-").FullName;
    private RuntimeAzureConfiguration store = null!;
    private DatabaseOptions runtime = null!;
    private DatabaseOptions migrator = null!;
    private DocumentProcessingOptions documents = null!;
    private readonly CloudExecutionOptions execution = new();
    private readonly AzureDocumentIntelligenceOptions azure = new() { SubmissionTimeoutSeconds = 15, RequestTimeoutSeconds = 15 };
    private IConfiguration host = null!;
    private const string SyntheticKey = "synthetic-azure-key-never-real";

    public async Task InitializeAsync()
    {
        using var fixture = JsonDocument.Parse(await File.ReadAllTextAsync(Environment.GetEnvironmentVariable("OCR_PROVIDER_TEST_FIXTURE")
            ?? throw new InvalidOperationException("Explicit owned-server fixture required.")));
        var builder = new NpgsqlConnectionStringBuilder { Host = fixture.RootElement.GetProperty("socket_directory").GetString(),
            Username = "postgres", Database = "postgres", SslMode = SslMode.Disable, Pooling = false };
        await using var admin = new NpgsqlConnection(builder.ConnectionString);
        await admin.OpenAsync();
        await using (var marker = new NpgsqlCommand("SELECT value FROM adi_test_fixture.identity", admin))
            Assert.Equal(fixture.RootElement.GetProperty("identity").GetGuid(), (Guid)(await marker.ExecuteScalarAsync())!);
        var suffix = Guid.NewGuid().ToString("N");
        var db = "azure_config_" + suffix; var role = "azure_runtime_" + suffix;
        await using (var create = new NpgsqlCommand($"CREATE ROLE {role} LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS", admin))
            await create.ExecuteNonQueryAsync();
        await using (var create = new NpgsqlCommand($"CREATE DATABASE {db}", admin)) await create.ExecuteNonQueryAsync();
        builder.Database = db;
        migrator = Db(builder.ConnectionString, role);
        await PostgresMigrations.ApplyProviderExecutionAsync(migrator, new() { TerminalRetentionSeconds = 1 });
        builder.Username = role; runtime = Db(builder.ConnectionString, role);
        foreach (var name in new[] { "extract.py", "prepare.py", "prepare_image.py", "assemble.py" })
            await File.WriteAllTextAsync(Path.Combine(root, name), "synthetic measured helper");
        documents = new() { MaximumInputBytes = 1024, MaximumTextBytes = 1024, ContractsRoot = Path.Combine(AppContext.BaseDirectory, "contracts"),
            PythonExecutable = "/bin/true", ProcessSessionExecutable = "/bin/true", PdfValidationExecutable = "/bin/true",
            PdfTextExecutable = "/bin/true", PdfRasterExecutable = "/bin/true", ExtractionScript = Path.Combine(root, "extract.py"),
            ImagePreparationScript = Path.Combine(root, "prepare.py"), PdfAssemblyScript = Path.Combine(root, "assemble.py"),
            PdfAValidatorExecutable = Path.Combine(root, "absent"), ScratchRoot = root,
            TikaEndpoint = "https://synthetic.test/tika/", GotenbergEndpoint = "https://synthetic.test/gotenberg/" };
        host = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
            ["Ocr:AllowedProviders:0"] = "local", ["Ocr:AllowedProviders:1"] = "azure-document-intelligence" }).Build();
        store = Reopen();
    }

    private RuntimeAzureConfiguration Reopen() => new(new PostgresDatabase(runtime),
        DataProtectionProvider.Create(new DirectoryInfo(root), c => c.SetApplicationName("azure-test")),
        Options.Create(documents), Options.Create(execution), Options.Create(azure), host);
    private static DatabaseOptions Db(string connection, string role) => new() { ConnectionString = connection, RuntimeRole = role,
        AllowUnencryptedIsolatedDatabase = true, IsolatedSynthetic = true, MaximumPoolSize = 8 };
    private static AzureConfigurationUpdate Update(long revision = 0, string? key = SyntheticKey, bool authorized = false,
        string endpoint = "https://synthetic.cognitiveservices.azure.com/") => new() {
        OperationId = Guid.NewGuid(), ExpectedRevision = revision, Endpoint = endpoint, ApiKey = key, Authorized = authorized };
    private Task<AzureConfigurationStatus> Save(AzureConfigurationUpdate request) => store.UpdateAsync(request, "synthetic-admin", Guid.NewGuid(), default);
    public Task DisposeAsync() { Directory.Delete(root, true); return Task.CompletedTask; }

    [Fact]
    public async Task FreshConfigurationIsUnauthorizedEncryptedAndSurvivesRecreation()
    {
        var empty = await store.ReadAsync(default);
        Assert.False(empty.Configured); Assert.False(empty.Authorized);
        var accepted = await Save(Update());
        Assert.True(accepted.Configured); Assert.False(accepted.Authorized);
        await Assert.ThrowsAsync<AzureConfigurationConflict>(() => Reopen().UpdateAsync(new() { OperationId = Guid.NewGuid(), ExpectedRevision = 0,
            Endpoint = "", Authorized = false }, "test", Guid.NewGuid(), default));
        var reopened = await Reopen().ReadAsync(default);
        Assert.Equal(accepted.PolicyDigest, reopened.PolicyDigest);
        Assert.Equal(SyntheticKey, (await Reopen().FindAsync(accepted.PolicyDigest!, default))!.Key);
        await using var connection = new NpgsqlConnection(runtime.ConnectionString); await connection.OpenAsync();
        foreach (var column in new[] { "SELECT protected_configuration FROM ocr_service.azure_policies", "SELECT protected_operation FROM ocr_service.azure_configuration_operations" })
        {
            await using var query = new NpgsqlCommand(column, connection);
            Assert.DoesNotContain(SyntheticKey, (string)(await query.ExecuteScalarAsync())!);
        }
        Assert.DoesNotContain(SyntheticKey, JsonSerializer.Serialize(reopened));
    }

    [Fact]
    public async Task ExactRetriesAreDurableButConflictingOrSupersededReplaysAreRejected()
    {
        var request = Update(); var accepted = await Save(request);
        Assert.Equal(accepted.PolicyDigest, (await Reopen().UpdateAsync(request, "test", Guid.NewGuid(), default)).PolicyDigest);
        request.ApiKey = "different-synthetic-key";
        await Assert.ThrowsAsync<AzureConfigurationConflict>(() => Save(request));
        request.ApiKey = SyntheticKey;
        await Save(Update(1, null, true));
        await Assert.ThrowsAsync<AzureConfigurationConflict>(() => Save(request));
    }

    [Fact]
    public async Task RotationPreservesAcceptedIdentityAndLocalRevocationDoesNotEraseCredentials()
    {
        var first = await Save(Update(authorized: true));
        var oldBinding = store.Resolve(first.PolicyDigest!, true)!.Policy;
        var second = await Save(Update(1, "rotated-synthetic-key", true));
        Assert.NotEqual(first.PolicyDigest, second.PolicyDigest);
        Assert.Equal(SyntheticKey, (await store.FindAsync(first.PolicyDigest!, default))!.Key);
        Assert.Equal(oldBinding, store.Resolve(first.PolicyDigest!, false)!.Policy);
        Assert.False(store.Resolve(first.PolicyDigest!, true)!.IsExecutable);
        var local = await Save(Update(2, null, false, ""));
        Assert.False(local.Authorized); Assert.True(local.Configured);
        Assert.False(store.Resolve(second.PolicyDigest!, true)!.IsExecutable);
        var back = await Save(Update(3, null, true));
        Assert.Equal(second.PolicyDigest, back.PolicyDigest);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistoricalFilesAreSealedWithoutOverridingUiAuthorityOrGrantingAuthorization(bool uiConfigured)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Linux credential fixture required.");
        AzureConfigurationStatus? ui = uiConfigured ? await Save(Update(authorized: true)) : null;
        var keyFile = Path.Combine(root, "retained-key");
        await File.WriteAllTextAsync(keyFile, "synthetic-retained-key");
        File.SetUnixFileMode(keyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var retained = new AzureDocumentIntelligenceOptions {
            Endpoint = "https://retained.cognitiveservices.azure.com/", AllowedEndpointHosts = ["retained.cognitiveservices.azure.com"],
            ResourceAlias = "retained", ApiKeyFile = keyFile, SubmissionTimeoutSeconds = 15, RequestTimeoutSeconds = 15 };
        var bytes = CloudManifest.Measure(retained, documents, execution);
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var path = Path.Combine(root, "retained-manifest.json"); await File.WriteAllBytesAsync(path, bytes);
        var policy = new OcrProviderOptions { PolicyManifestPath = path, PolicyManifestSha256 = digest };
        await store.ImportLegacyAsync(policy, retained, documents, execution, default);
        var current = await store.ReadAsync(default);
        Assert.Equal(ui?.PolicyDigest ?? digest, current.PolicyDigest);
        Assert.Equal(ui?.Authorized ?? false, current.Authorized);
        Assert.Equal(ui?.Revision ?? 0, current.Revision);
        Assert.Equal("synthetic-retained-key", (await store.FindAsync(digest, default))!.Key);
        await File.WriteAllTextAsync(keyFile, "synthetic-file-changed-after-import");
        await store.ImportLegacyAsync(policy, retained, documents, execution, default);
        Assert.Equal("synthetic-retained-key", (await store.FindAsync(digest, default))!.Key);
        Assert.True(File.Exists(keyFile)); Assert.True(File.Exists(path));
    }

    [Theory]
    [InlineData("https://127.0.0.1/")]
    [InlineData("http://synthetic.cognitiveservices.azure.com/")]
    [InlineData("https://synthetic.cognitiveservices.azure.com.evil.test/")]
    [InlineData("https://synthetic.cognitiveservices.azure.com/path")]
    [InlineData("https://user@synthetic.cognitiveservices.azure.com/")]
    [InlineData("https://synthetic.cognitiveservices.azure.com/?x=1")]
    public async Task UnsupportedEndpointsCannotMutateCurrentPolicy(string endpoint)
    {
        var accepted = await Save(Update());
        await Assert.ThrowsAsync<AzureConfigurationInvalid>(() => Save(Update(1, endpoint: endpoint)));
        Assert.Equal(accepted.PolicyDigest, (await store.ReadAsync(default)).PolicyDigest);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("********")]
    [InlineData("synthetic\ninjection")]
    public async Task MissingAndMaskedCredentialsCannotBecomeNewKeys(string? key) =>
        await Assert.ThrowsAsync<AzureConfigurationInvalid>(() => Save(Update(key: key)));

    [Fact]
    public async Task ConcurrentSavesAdmitOnlyOneRevision()
    {
        async Task<bool> TrySave() { try { await Save(Update()); return true; } catch (AzureConfigurationConflict) { return false; } }
        Assert.Single(await Task.WhenAll(TrySave(), TrySave()), accepted => accepted);
        Assert.Equal(1, (await store.ReadAsync(default)).Revision);
    }

    [Fact]
    public async Task UnusedOldCredentialsExpireButPendingJobsKeepTheirVersion()
    {
        var first = await Save(Update());
        var second = await Save(Update(1, "rotated-synthetic-key"));
        var third = await Save(Update(2, "latest-synthetic-key"));
        await using var connection = new NpgsqlConnection(migrator.ConnectionString); await connection.OpenAsync();
        await using (var age = new NpgsqlCommand("UPDATE ocr_service.azure_policies SET created_at=clock_timestamp()-interval '1 day'", connection))
            await age.ExecuteNonQueryAsync();
        await using (var held = new NpgsqlCommand("INSERT INTO ocr_service.jobs(request_id,generation,request_body,fingerprint) VALUES (@id,1,@body,@hash)", connection))
        {
            held.Parameters.AddWithValue("id", Guid.NewGuid()); held.Parameters.AddWithValue("hash", new string('a', 64));
            held.Parameters.AddWithValue("body", JsonSerializer.Serialize(new { snapshot = new { execution_policy = new { manifest_digest = first.PolicyDigest } } }));
            await held.ExecuteNonQueryAsync();
        }
        Assert.Equal(1, await store.RetireUnusedCredentialsAsync(default));
        Assert.Equal(SyntheticKey, (await store.FindAsync(first.PolicyDigest!, default))!.Key);
        Assert.Equal("", (await store.FindAsync(second.PolicyDigest!, default))!.Key);
        Assert.Equal("latest-synthetic-key", (await store.FindAsync(third.PolicyDigest!, default))!.Key);
    }
}
