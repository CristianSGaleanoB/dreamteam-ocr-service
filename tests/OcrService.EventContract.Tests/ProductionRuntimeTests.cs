using OcrEventContracts = PaperlessAcl.Contracts.G5Contracts;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OcrService.Application.Configuration;
using OcrService.Application.Jobs;
using OcrService.Application.Messaging;
using OcrService.Application.Providers;
using OcrService.Infrastructure.Contracts;
using OcrService.Infrastructure.Messaging;
using OcrService.Infrastructure.Persistence;
using OcrService.Infrastructure.Trust;
using PaperlessAcl.Contracts;

namespace OcrService.EventContract.Tests;

[SupportedOSPlatform("linux")]
public sealed partial class ProductionRuntimeTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("ocr-production-policy-").FullName;
    private static string ContractsRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../contracts"));
    private static string Catalog => CanonicalCatalog.Verify(ContractsRoot);

    [Fact]
    public void SecureBrokerNeedsNoSyntheticOrGeneralDeclaration()
    {
        var options = new BrokerOptions
        {
            Endpoint = "broker:6380", Username = "worker", PasswordFile = "/private/password",
            CertificateAuthorityFile = "/private/ca.pem", ServerName = "broker",
            RequestStream = "requests", OutcomeStream = "outcomes", DeadLetterStream = "dead",
            RequestGroup = "workers", ConsumerName = "worker-1"
        };
        Assert.True(options.IsValid());
        options.CertificateAuthorityFile = "";
        Assert.False(options.IsValid());
        options.CertificateAuthorityFile = "/private/ca.pem";
        options.OutcomeStream = options.RequestStream;
        Assert.False(options.IsValid());
    }

    [Fact]
    public void ObsoleteIsolationLabelsCannotRejectSecureConfiguration()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Broker:IsolatedSynthetic"] = "true", ["Broker:IsolatedGeneral"] = "true",
            ["Database:IsolatedSynthetic"] = "true", ["Database:IsolatedGeneral"] = "true"
        }).Build();
        var broker = new BrokerOptions
        {
            Endpoint = "broker:6380", Username = "worker", PasswordFile = "/private/password",
            CertificateAuthorityFile = "/private/ca.pem", ServerName = "broker",
            RequestStream = "requests", OutcomeStream = "outcomes", DeadLetterStream = "dead",
            RequestGroup = "workers", ConsumerName = "worker-1"
        };
        configuration.GetSection("Broker").Bind(broker);
        Assert.True(broker.IsValid());
        var database = new DatabaseOptions { ConnectionString = "Host=db;Database=ocr;Username=worker;SSL Mode=VerifyFull" };
        configuration.GetSection("Database").Bind(database);
        Assert.True(PostgresDatabase.IsValid(database));
    }

    [Theory]
    [InlineData("VerifyFull", false, false, true)]
    [InlineData("Require", false, false, false)]
    [InlineData("VerifyCA", false, false, false)]
    [InlineData("Prefer", false, false, false)]
    [InlineData("Disable", false, false, false)]
    [InlineData("Disable", true, false, false)]
    [InlineData("Disable", true, true, true)]
    public void DatabaseStillRequiresVerifyFullOutsideExplicitSyntheticException(
        string tls, bool allowPlaintext, bool synthetic, bool valid)
    {
        var options = new DatabaseOptions
        {
            ConnectionString = $"Host=db;Database=ocr;Username=worker;SSL Mode={tls}",
            IsolatedSynthetic = synthetic, AllowUnencryptedIsolatedDatabase = allowPlaintext
        };
        Assert.Equal(valid, PostgresDatabase.IsValid(options));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void GeneralMessagingRejectsMissingOcrOrPlaintextEvenWithSyntheticLabels(bool processingEnabled, bool plaintext)
    {
        var configuration = Configuration(processingEnabled, plaintext);
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddOcrMessaging(configuration));
    }

    [Fact]
    public void GeneralDatabaseCompositionCannotUsePlaintextEvenWithoutMessaging()
    {
        var values = new Dictionary<string, string?>
        {
            ["Engine:Profile"] = "General", ["Database:IsolatedSynthetic"] = "true",
            ["Database:AllowUnencryptedIsolatedDatabase"] = "true",
            ["ConnectionStrings:OcrDb"] = "Host=db;Database=ocr;Username=worker;SSL Mode=Disable"
        };
        var services = new ServiceCollection().AddOcrDatabaseOptions(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        using var provider = services.BuildServiceProvider();
        Assert.Throws<Microsoft.Extensions.Options.OptionsValidationException>(() =>
            provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<DatabaseOptions>>().Value);
    }

    [Theory]
    [InlineData("VerifyFull", true)]
    [InlineData("Require", false)]
    public void GeneralDatabaseStartupValidationUsesTlsRatherThanEnvironmentDeclarations(string tls, bool valid)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Engine:Profile"] = "General",
            ["ConnectionStrings:OcrDb"] = $"Host=db;Database=ocr;Username=worker;SSL Mode={tls}"
        }).Build();
        using var provider = new ServiceCollection().AddOcrDatabaseOptions(configuration).BuildServiceProvider();
        var validator = provider.GetRequiredService<Microsoft.Extensions.Options.IStartupValidator>();
        if (valid) validator.Validate();
        else Assert.Throws<Microsoft.Extensions.Options.OptionsValidationException>(() => validator.Validate());
    }

    [Theory]
    [InlineData("Trust:Enabled")]
    [InlineData("Artifacts:Enabled")]
    public void GeneralMessagingCannotDisableTrustOrArtifactValidation(string setting)
    {
        var configuration = Configuration(true, false);
        configuration[setting] = "false";
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddOcrMessaging(configuration));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MessagingResolvesCompleteMultiformatContractsWithOrWithoutHostRegistration(bool hostRegisters)
    {
        using var vector = JsonDocument.Parse(File.ReadAllText(Path.Combine(Catalog, "vectors/g5.v5.json")));
        var engine = vector.RootElement.GetProperty("engine_digest").GetString()!;
        var multiformat = vector.RootElement.GetProperty("multiformat_engine_digest").GetString()!;
        var services = new ServiceCollection();
        services.Configure<EngineOptions>(o =>
        {
            o.Profile = OcrExecutionProfile.General; o.ContractsRoot = ContractsRoot;
            o.ManifestSha256 = engine; o.MultiformatEnabled = true; o.MultiformatManifestSha256 = multiformat;
        });
        var expected = new OcrEventContracts(Catalog, engine, multiformat);
        if (hostRegisters) services.AddSingleton(expected);
        services.AddOcrMessaging(Configuration(true, false));
        using var provider = services.BuildServiceProvider();
        var actual = provider.GetRequiredService<OcrEventContracts>();
        Assert.Equal(multiformat, actual.MultiformatEngineDigest);
        if (hostRegisters) Assert.Same(expected, actual);
        Assert.NotEmpty(actual.Read(vector.RootElement.GetProperty("request").GetRawText()));
        var changed = System.Text.Json.Nodes.JsonNode.Parse(vector.RootElement.GetProperty("request").GetRawText())!;
        changed["snapshot"]!["engine_manifest"]!["digest"] = new string('d', 64);
        Assert.Throws<ContractException>(() => actual.Read(changed.ToJsonString()));
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("missing-signature")]
    [InlineData("tampered")]
    [InlineData("disabled-authoritative")]
    [InlineData("synthetic-engine")]
    [InlineData("expired")]
    public async Task GeneralAdmissionNeedsTrustAndCapabilityButNoEnvironmentDeclaration(string change)
    {
        var (worker, streams, jobs, message) = Worker(change);
        var result = await worker.HandleAsync(message);
        if (change == "valid")
        {
            Assert.Equal(DeliveryDisposition.Pending, result);
            Assert.Equal(1, jobs.Admissions);
            Assert.Empty(streams.Acks);
            Assert.Empty(streams.Reasons);
        }
        else
        {
            Assert.Equal(DeliveryDisposition.Quarantined, result);
            Assert.Equal(0, jobs.Admissions);
            Assert.Single(streams.Acks);
            Assert.Single(streams.Reasons);
        }
    }

    [Fact]
    public async Task GeneralTransientStorageFailureRetainsDeliveryAndRetriesTheSameIdentity()
    {
        var (worker, streams, jobs, message) = Worker("valid");
        jobs.Unavailable = true;
        await Assert.ThrowsAsync<OcrStorageException>(() => worker.HandleAsync(message));
        Assert.Empty(streams.Acks);
        Assert.Empty(streams.Reasons);
        jobs.Unavailable = false;
        Assert.Equal(DeliveryDisposition.Pending, await worker.HandleAsync(message));
        Assert.Equal(1, jobs.Admissions);
        Assert.Empty(streams.Acks);
    }

    [Fact]
    public async Task GeneralCompletedDuplicateAcknowledgesSavedOutcomeWithoutReexecution()
    {
        var (worker, streams, jobs, message) = Worker("valid");
        jobs.Completed = true;
        Assert.Equal(DeliveryDisposition.Duplicate, await worker.HandleAsync(message));
        Assert.Single(streams.Acks);
        Assert.Empty(streams.Reasons);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task ValidGeneralRedeliveryIsNotQuarantinedByTheSyntheticDeliveryBudget(int schemaVersion)
    {
        var (worker, streams, jobs, message) = Worker("valid", schemaVersion);

        Assert.Equal(DeliveryDisposition.Pending, await worker.HandleAsync(message with { DeliveryCount = 7 }));
        Assert.Equal(1, jobs.Admissions);
        Assert.Empty(streams.Acks);
        Assert.Empty(streams.Reasons);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task EveryGeneralSchemaCanBeAdmittedWithoutSyntheticDeclarations(int schemaVersion)
    {
        var (worker, streams, jobs, message) = Worker("valid", schemaVersion);
        Assert.Equal(DeliveryDisposition.Pending, await worker.HandleAsync(message));
        Assert.Equal(1, jobs.Admissions);
        Assert.Empty(streams.Acks);
        Assert.Empty(streams.Reasons);
    }

    [Theory]
    [InlineData(5, "azure-document-intelligence")]
    [InlineData(6, "local")]
    public async Task NewRequestsUseTheirProviderIndependentlyOfDeploymentDefault(int schemaVersion, string selected)
    {
        var (worker, streams, jobs, message) = Worker("valid", schemaVersion, selected);
        Assert.Equal(DeliveryDisposition.Pending, await worker.HandleAsync(message));
        Assert.Equal(1, jobs.Admissions);
        Assert.Empty(streams.Reasons);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public async Task UnavailableProvidersAreRejectedBeforeAdmission(int schemaVersion)
    {
        var (worker, streams, jobs, message) = Worker("provider-disabled", schemaVersion);
        Assert.Equal(DeliveryDisposition.Quarantined, await worker.HandleAsync(message));
        Assert.Equal(0, jobs.Admissions);
        Assert.Equal(["PROVIDER_SELECTION"], streams.Reasons);
    }

    [Theory]
    [InlineData(5, "azure-document-intelligence")]
    [InlineData(6, "local")]
    public async Task AcceptedRequestsKeepTheirProviderAfterSelectionChanges(int schemaVersion, string selected)
    {
        var (worker, streams, jobs, message) = Worker("valid", schemaVersion, selected);
        jobs.Completed = true;
        Assert.Equal(DeliveryDisposition.Duplicate, await worker.HandleAsync(message));
        Assert.Equal(1, jobs.Admissions);
        Assert.Empty(streams.Reasons);
        Assert.Single(streams.Acks);
    }

    private static IConfiguration Configuration(bool processingEnabled, bool plaintext) => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?>
        {
            ["Engine:Profile"] = "General", ["G5:Enabled"] = processingEnabled.ToString(), ["Broker:Enabled"] = "true",
            ["Trust:Enabled"] = "true", ["Artifacts:Enabled"] = "true",
            ["Database:IsolatedSynthetic"] = plaintext.ToString(),
            ["Database:AllowUnencryptedIsolatedDatabase"] = plaintext.ToString()
        }).Build();

    private (OcrRequestWorker Worker, Streams Streams, Jobs Jobs, StreamDelivery Message) Worker(string change, int schemaVersion = 5, string? selectedProvider = null, Microsoft.Extensions.Logging.ILogger<OcrRequestWorker>? logger = null, bool execute = false, bool interrupt = false)
    {
        using var vector = JsonDocument.Parse(File.ReadAllText(Path.Combine(Catalog, $"vectors/g5.v{schemaVersion}.json")));
        var cloudPin = schemaVersion == 6
            ? vector.RootElement.GetProperty("request").GetProperty("snapshot").GetProperty("engine_manifest").GetProperty("digest").GetString()! : null;
        var contracts = new OcrEventContracts(Catalog, vector.RootElement.GetProperty("engine_digest").GetString()!,
            vector.RootElement.TryGetProperty("multiformat_engine_digest", out var digest) ? digest.GetString() : null,
            cloudPin is null ? null : [new(new("azure-document-intelligence", 1, vector.RootElement.GetProperty("policy_manifest_digest").GetString()!), cloudPin)]);
        var events = new OcrJobEventContracts(contracts);
        var requestNode = System.Text.Json.Nodes.JsonNode.Parse(vector.RootElement.GetProperty("request").GetRawText())!;
        var outcomeNode = System.Text.Json.Nodes.JsonNode.Parse(vector.RootElement.TryGetProperty("completed", out var completed)
            ? completed.GetRawText() : vector.RootElement.GetProperty("request").GetRawText())!;
        requestNode["purpose"] = "authoritative";
        outcomeNode["purpose"] = "authoritative";
        var request = contracts.Read(requestNode.ToJsonString());
        var outcome = contracts.Read(outcomeNode.ToJsonString());
        var now = DateTimeOffset.UtcNow;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var privateKey = Path.Combine(root, "test-key.pem");
        File.WriteAllText(privateKey, key.ExportPkcs8PrivateKeyPem());
        File.SetUnixFileMode(privateKey, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var registryFile = Path.Combine(root, "test-registry.json");
        var registry = JsonSerializer.SerializeToUtf8Bytes(new
        {
            registry_version = 1, keys = new[] { new
            {
                key_id = "test-acl", principal = TrustParties.Acl, alg = "ES256",
                public_key = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()), environment = "test",
                event_types = new[] { "DocumentReceived" }, not_before = now.AddDays(-1).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                not_after = now.AddDays(1).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"), compromised = false
            } }
        });
        File.WriteAllBytes(registryFile, registry);
        var verifier = new EventVerifier(TrustKeyRegistry.Load(registryFile, Convert.ToHexStringLower(SHA256.HashData(registry))),
            "test", TrustParties.Service);
        using var body = JsonDocument.Parse(request);
        var signer = new EventSigner(privateKey, "test-acl", TrustParties.Acl, "test");
        var signedAt = change == "expired" ? now.AddHours(-1) : now;
        var sidecar = signer.Sign(request, "DocumentReceived", body.RootElement.GetProperty("event_id").GetString()!,
            body.RootElement.GetProperty("request_id").GetString()!, TrustParties.Acl, TrustParties.Service,
            signedAt, signedAt.AddMinutes(1));
        var jobs = new Jobs(events, request, outcome) { Execute = execute };
        var streams = new Streams();
        List<OcrProviderPolicy> policies = [new("local", 1, contracts.EngineDigest, contracts.EngineDigest)];
        if (contracts.MultiformatEngineDigest is { Length: 64 } localPin && localPin != contracts.EngineDigest)
            policies.Add(new("local", 1, localPin, localPin));
        if (cloudPin is not null) policies.Add(new("azure-document-intelligence", 1, cloudPin, cloudPin));
        var resolver = new OcrProviderResolver(new OcrProviderOptions
        {
            Provider = selectedProvider ?? "local", CloudEnabled = true,
            AllowedProviders = change == "provider-disabled" ? [] : ["local", "azure-document-intelligence"]
        }, policies);
        var delivery = new DeliveryOptions { MaximumDeliveryCount = 3, MaximumPublicationAttempts = 3, PublicationBackoffMilliseconds = 10 };
        var artifacts = new FailingArtifacts(interrupt);
        var execution = new OcrJobExecutor(jobs, events, new(contracts, artifacts, null), artifacts, delivery);
        var worker = new OcrRequestWorker(streams, jobs, null!, events, execution, verifier,
            new BrokerOptions { ConsumerName = "test-worker" }, delivery,
            logger ?? NullLogger<OcrRequestWorker>.Instance, new OcrAdmissionOptions { Enabled = true, AuthoritativeEnabled = change != "disabled-authoritative" },
            new EngineOptions { Profile = change == "synthetic-engine" ? OcrExecutionProfile.I7Synthetic : OcrExecutionProfile.General },
            providerResolver: resolver);
        return (worker, streams, jobs, new StreamDelivery("1-0", change == "tampered" ? request.Replace("authoritative", "compare", StringComparison.Ordinal) : request, 1,
            change == "missing-signature" ? null : sidecar));
    }

    private sealed class Jobs(OcrJobEventContracts contracts, string request, string outcome) : IJobStore
    {
        public int Admissions { get; private set; }
        public bool Unavailable { get; set; }
        public bool Completed { get; set; }
        public bool Execute { get; set; }
        public bool Retained { get; set; }
        public long Revision { get; set; }
        public ExecutionLease? Lease { get; set; }
        private string savedOutcome = outcome;
        private JobSnapshot Job => new(contracts.ReadRequest(request).Job, request,
            Completed ? JobState.Completed : Lease is not null ? JobState.Leased : JobState.Pending,
            Revision, Lease, Completed ? savedOutcome : null, DateTimeOffset.UtcNow);
        public Task<JobSnapshot?> ReadAsync(JobKey key, CancellationToken cancellationToken = default) => Unavailable
            ? Task.FromException<JobSnapshot?>(new OcrStorageException(StorageFailureKind.Unavailable))
            : Task.FromResult<JobSnapshot?>(Completed || Retained ? Job : null);
        public Task<AdmissionResult> AdmitAsync(string body, CancellationToken cancellationToken = default)
        {
            Admissions++; Assert.Equal(request, body);
            var disposition = Retained ? AdmissionDisposition.Duplicate : AdmissionDisposition.Admitted;
            Retained = true;
            return Task.FromResult(new AdmissionResult(disposition, Job));
        }
        public Task<ExecutionLease?> TryAcquireAsync(JobKey key, string owner, CancellationToken cancellationToken = default)
        {
            if (Execute) Lease = new(key, Guid.NewGuid(), owner, DateTimeOffset.UtcNow.AddMinutes(1), ++Revision);
            return Task.FromResult(Lease);
        }
        public Task<ExecutionLease?> RenewAsync(ExecutionLease lease, CancellationToken cancellationToken = default) => Task.FromResult(Lease);
        public Task<CompletionDisposition> CompleteAsync(ExecutionLease lease, string body, CancellationToken cancellationToken = default)
        {
            contracts.ValidateBinding(request, body);
            savedOutcome = body; Completed = true; Lease = null;
            return Task.FromResult(CompletionDisposition.Completed);
        }
    }

    private sealed class Streams : IEventStreams
    {
        public List<string> Acks { get; } = [];
        public List<string> Reasons { get; } = [];
        public Task AcknowledgeAsync(string id, CancellationToken cancellationToken) { Acks.Add(id); return Task.CompletedTask; }
        public Task QuarantineAsync(StreamDelivery delivery, string? eventId, string reason, CancellationToken cancellationToken)
        { Reasons.Add(reason); return Task.CompletedTask; }
        public Task<IReadOnlyList<StreamDelivery>> ReadRequestsAsync(CancellationToken cancellationToken) => throw new InvalidOperationException();
        public Task<string> PublishOutcomeAsync(string body, CancellationToken cancellationToken) => throw new InvalidOperationException();
    }

    public void Dispose() => Directory.Delete(root, true);
}
