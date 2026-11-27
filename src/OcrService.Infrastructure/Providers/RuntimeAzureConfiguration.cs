using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using OcrService.Application.Configuration;
using OcrService.Application.Providers;
using OcrService.Infrastructure.Engines.AzureDocumentIntelligence;
using OcrService.Infrastructure.Persistence;
using PaperlessAcl.Contracts;

namespace OcrService.Infrastructure.Providers;

/// <summary>Encrypted immutable provider versions, transactional activation and idempotent administration.
/// DRAFT pending Critical review. Key material lives outside the database and is never returned.</summary>
public sealed class RuntimeAzureConfiguration(PostgresDatabase database, IDataProtectionProvider protection,
    IOptions<DocumentProcessingOptions> documents, IOptions<CloudExecutionOptions> execution,
    IOptions<AzureDocumentIntelligenceOptions> azureTemplate, Microsoft.Extensions.Configuration.IConfiguration hostConfiguration) : IAzureConfigurationAdministration
{
    private readonly IDataProtector protector = protection.CreateProtector("sd6.ocr.azure.configuration.v1");
    public sealed class Version
    {
        public AzureDocumentIntelligenceOptions Azure { get; set; } = new();
        public CloudExecutionOptions Execution { get; set; } = new();
        public DocumentProcessingOptions Documents { get; set; } = new();
        public string Key { get; set; } = "";
        public byte[] Manifest { get; set; } = [];
    }
    private sealed record Operation(string RequestDigest, AzureConfigurationStatus Result);
    private static string RequestDigest(AzureConfigurationUpdate request) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request)));

    public async Task<AzureConfigurationStatus> ReadAsync(CancellationToken ct)
    {
        var status = await database.ReadAsync<AzureConfigurationStatus>(async (connection, token) =>
        {
            await using var command = PostgresDatabase.Command(connection, null, """
                SELECT revision,authorized,policy_digest,
                    (SELECT protected_configuration FROM ocr_service.azure_policies WHERE digest=policy_digest),
                    ARRAY(SELECT digest FROM ocr_service.azure_policies ORDER BY digest)
                FROM ocr_service.azure_configuration WHERE singleton
                """);
            await using var reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) throw new InvalidDataException("Azure configuration unavailable.");
            var configured = !reader.IsDBNull(2);
            var version = configured ? Decode(reader.GetString(3)) : null;
            return new(reader.GetInt64(0), configured, reader.GetBoolean(1), configured ? reader.GetString(2) : null,
                version?.Azure.Endpoint ?? "", reader.GetFieldValue<string[]>(4));
        }, ct);
        foreach (var digest in status.PolicyDigests)
        {
            var version = await FindAsync(digest, ct) ?? throw new InvalidDataException("Retained cloud policy unavailable.");
            if (Convert.ToHexStringLower(SHA256.HashData(version.Manifest)) != digest) throw new InvalidDataException("Retained cloud policy integrity mismatch.");
        }
        return status;
    }

    public Task<Version?> FindAsync(string digest, CancellationToken ct) => database.ReadAsync(async (connection, token) =>
    {
        await using var command = PostgresDatabase.Command(connection, null,
            "SELECT protected_configuration FROM ocr_service.azure_policies WHERE digest=@digest", ("digest", digest));
        var value = await command.ExecuteScalarAsync(token);
        return value is string encoded ? Decode(encoded) : null;
    }, ct);

    public CloudExecutionBinding? Binding(string digest)
    {
        var version = FindAsync(digest, CancellationToken.None).GetAwaiter().GetResult();
        if (version is null) return null;
        if (Convert.ToHexStringLower(SHA256.HashData(version.Manifest)) != digest) throw new InvalidDataException("Retained cloud policy integrity mismatch.");
        return new(new(OcrProviderPolicy.AzureDocumentIntelligence, 1, digest), digest);
    }

    public OcrProviderResolution? Resolve(string digest, bool admission)
    {
        var version = FindAsync(digest, CancellationToken.None).GetAwaiter().GetResult();
        if (version is null) return null;
        var binding = new ProviderExecutionBinding(new(OcrProviderPolicy.AzureDocumentIntelligence, 1, digest, digest), version.Azure.ResourceAlias, version.Azure.ModelId, version.Azure.ApiVersion);
        var status = ReadAsync(CancellationToken.None).GetAwaiter().GetResult();
        if (!OcrProviderConfiguration.Bind(hostConfiguration).AllowedProviders.Contains(OcrProviderPolicy.AzureDocumentIntelligence, StringComparer.Ordinal))
            return new(binding.Policy, OcrProviderAvailability.NotAllowed);
        return new(binding.Policy, !admission || status.Authorized && status.PolicyDigest == digest
            ? OcrProviderAvailability.Available : OcrProviderAvailability.CloudDisabled);
    }

    public Task<AzureConfigurationStatus> UpdateAsync(AzureConfigurationUpdate request, string actor, Guid correlation, CancellationToken ct) =>
        database.WriteAsync(async (connection, transaction, token) =>
        {
            if (request.OperationId == Guid.Empty || request.ExpectedRevision < 0) throw new AzureConfigurationInvalid();
            await using (var gate = PostgresDatabase.Command(connection, transaction,
                "SELECT pg_advisory_xact_lock(1966656837)")) await gate.ExecuteNonQueryAsync(token);
            await using (var replay = PostgresDatabase.Command(connection, transaction,
                "SELECT protected_operation FROM ocr_service.azure_configuration_operations WHERE operation_id=@id", ("id", request.OperationId)))
            {
                if (await replay.ExecuteScalarAsync(token) is string encoded)
                {
                    var saved = JsonSerializer.Deserialize<Operation>(protector.Unprotect(encoded)) ?? throw new InvalidDataException();
                    if (saved.RequestDigest != RequestDigest(request)) throw new AzureConfigurationConflict();
                    await using var latest = PostgresDatabase.Command(connection, transaction,
                        "SELECT revision FROM ocr_service.azure_configuration WHERE singleton");
                    if (await latest.ExecuteScalarAsync(token) is not long current || current != saved.Result.Revision)
                        throw new AzureConfigurationConflict();
                    return saved.Result;
                }
            }
            long revision; string? previousDigest; Version? previous;
            await using (var select = PostgresDatabase.Command(connection, transaction, """
                SELECT revision,policy_digest,(SELECT protected_configuration FROM ocr_service.azure_policies WHERE digest=policy_digest)
                FROM ocr_service.azure_configuration WHERE singleton FOR UPDATE
                """))
            await using (var reader = await select.ExecuteReaderAsync(token))
            {
                if (!await reader.ReadAsync(token)) throw new InvalidDataException();
                revision = reader.GetInt64(0);
                previousDigest = reader.IsDBNull(1) ? null : reader.GetString(1);
                previous = reader.IsDBNull(2) ? null : Decode(reader.GetString(2));
            }
            if (revision != request.ExpectedRevision) throw new AzureConfigurationConflict();
            var key = request.ApiKey ?? previous?.Key;
            var endpoint = request.Endpoint;
            var digest = previousDigest;
            if (!string.IsNullOrEmpty(endpoint) || request.ApiKey is not null || request.Authorized)
            {
                if (string.IsNullOrEmpty(key) || key.Length > 4096 || key.All(c => c == '*') || key.Any(c => c < 33 || c > 126) ||
                    !Regex.IsMatch(endpoint, @"\Ahttps://[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.(?:cognitiveservices\.azure\.com|api\.cognitive\.microsoft\.com)/?\z",
                        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))) throw new AzureConfigurationInvalid();
                endpoint = endpoint.TrimEnd('/') + "/";
                var changed = previous is null || previous.Azure.Endpoint != endpoint || previous.Key != key;
                if (!changed)
                {
                    try { _ = Verify(previous!, previousDigest!); }
                    catch (Exception error) when (error is InvalidDataException or IOException) { changed = true; }
                }
                if (changed)
                {
                    var options = JsonSerializer.Deserialize<CloudExecutionOptions>(JsonSerializer.Serialize(execution.Value))!;
                    options.CredentialRevision = checked((int)(revision + 1));
                    options.SubmissionPaused = false;
                    var host = new Uri(endpoint).Host;
                    var azure = JsonSerializer.Deserialize<AzureDocumentIntelligenceOptions>(JsonSerializer.Serialize(azureTemplate.Value))!;
                    azure.Endpoint = endpoint;
                    azure.AllowedEndpointHosts = [host];
                    azure.ResourceAlias = host;
                    azure.ApiKeyFile = "/runtime/encrypted-credential";
                    var candidate = new Version
                    {
                        Key = key, Documents = documents.Value, Execution = options, Azure = azure
                    };
                    if (!candidate.Azure.IsValid() || !candidate.Documents.IsRuntimeValid() || !candidate.Execution.IsValid()) throw new AzureConfigurationInvalid();
                    var measured = JsonNode.Parse(CloudManifest.Measure(candidate.Azure, candidate.Documents, options))!.AsObject();
                    measured["credential_revision"] = options.CredentialRevision;
                    candidate.Manifest = JsonSerializer.SerializeToUtf8Bytes(measured);
                    digest = Convert.ToHexStringLower(SHA256.HashData(candidate.Manifest));
                    _ = Verify(candidate, digest);
                    using var client = AzureDocumentClient.CreateWithKey(candidate.Azure, key);
                    await using var insert = PostgresDatabase.Command(connection, transaction,
                        "INSERT INTO ocr_service.azure_policies(digest,protected_configuration) VALUES (@digest,@data)",
                        ("digest", digest), ("data", protector.Protect(JsonSerializer.Serialize(candidate))));
                    await insert.ExecuteNonQueryAsync(token);
                }
            }
            await using (var update = PostgresDatabase.Command(connection, transaction, """
                UPDATE ocr_service.azure_configuration SET revision=@revision,policy_digest=@digest,authorized=@authorized WHERE singleton
                """, ("revision", revision + 1), ("digest", (object?)digest ?? DBNull.Value), ("authorized", request.Authorized)))
                await update.ExecuteNonQueryAsync(token);
            string[] digests;
            await using (var select = PostgresDatabase.Command(connection, transaction, "SELECT ARRAY(SELECT digest FROM ocr_service.azure_policies ORDER BY digest)"))
                digests = (string[])(await select.ExecuteScalarAsync(token))!;
            var result = new AzureConfigurationStatus(revision + 1, digest is not null, request.Authorized, digest,
                string.IsNullOrEmpty(endpoint) ? previous?.Azure.Endpoint ?? "" : endpoint, digests);
            await using var operation = PostgresDatabase.Command(connection, transaction, """
                INSERT INTO ocr_service.azure_configuration_operations(operation_id,protected_operation,actor,correlation_id)
                VALUES (@id,@data,@actor,@correlation)
                """, ("id", request.OperationId), ("data", protector.Protect(JsonSerializer.Serialize(new Operation(RequestDigest(request), result)))),
                ("actor", actor), ("correlation", correlation));
            await operation.ExecuteNonQueryAsync(token);
            return result;
        }, ct);

    public async Task ImportLegacyAsync(OcrProviderOptions policy, AzureDocumentIntelligenceOptions azure,
        DocumentProcessingOptions retainedDocuments, CloudExecutionOptions retainedExecution, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(policy.PolicyManifestSha256) || await FindAsync(policy.PolicyManifestSha256, ct) is not null) return;
        var manifest = await File.ReadAllBytesAsync(policy.PolicyManifestPath, ct);
        if (Convert.ToHexStringLower(SHA256.HashData(manifest)) != policy.PolicyManifestSha256 || !azure.IsValid())
            throw new InvalidDataException("Retained deployment cloud binding is invalid.");
        var key = await AzureDocumentClient.ReadKeyAsync(azure.ApiKeyFile, ct);
        var version = new Version { Azure = azure, Key = key, Documents = retainedDocuments, Execution = retainedExecution, Manifest = manifest };
        await database.WriteAsync(async (connection, transaction, token) =>
        {
            await using (var gate = PostgresDatabase.Command(connection, transaction,
                "SELECT pg_advisory_xact_lock(1966656837)")) await gate.ExecuteNonQueryAsync(token);
            await using (var insert = PostgresDatabase.Command(connection, transaction,
                "INSERT INTO ocr_service.azure_policies(digest,protected_configuration) VALUES (@digest,@data) ON CONFLICT DO NOTHING",
                ("digest", policy.PolicyManifestSha256), ("data", protector.Protect(JsonSerializer.Serialize(version)))))
                await insert.ExecuteNonQueryAsync(token);
            await using var activate = PostgresDatabase.Command(connection, transaction,
                "UPDATE ocr_service.azure_configuration SET policy_digest=@digest WHERE singleton AND revision=0 AND policy_digest IS NULL",
                ("digest", policy.PolicyManifestSha256));
            await activate.ExecuteNonQueryAsync(token);
            return true;
        }, ct);
    }

    /// <summary>Erases inactive credential values after the existing checkpoint retention period,
    /// only when no unfinished, unpublished or review-held job still needs them. Policy evidence remains.</summary>
    public Task<int> RetireUnusedCredentialsAsync(CancellationToken ct) => database.WriteAsync(async (connection, transaction, token) =>
    {
        await using (var gate = PostgresDatabase.Command(connection, transaction,
            "SELECT pg_advisory_xact_lock(1966656837)")) await gate.ExecuteNonQueryAsync(token);
        var candidates = new List<(string Digest, string Protected)>();
        await using (var select = PostgresDatabase.Command(connection, transaction, """
            SELECT p.digest,p.protected_configuration FROM ocr_service.azure_policies p
            CROSS JOIN ocr_service.azure_configuration a CROSS JOIN ocr_service.checkpoint_capacity c
            WHERE a.singleton AND c.singleton AND p.digest IS DISTINCT FROM a.policy_digest
                AND p.created_at+make_interval(secs => c.terminal_retention_seconds) <= clock_timestamp()
                AND NOT EXISTS (
                    SELECT 1 FROM ocr_service.jobs j WHERE
                        j.request_body::jsonb #>> '{snapshot,execution_policy,manifest_digest}'=p.digest
                        AND (j.state <> 'completed'
                            OR j.updated_at+make_interval(secs => c.terminal_retention_seconds)>clock_timestamp()
                            OR EXISTS (SELECT 1 FROM ocr_service.outbox o WHERE o.request_id=j.request_id
                                AND o.generation=j.generation AND o.published_at IS NULL)
                            OR EXISTS (SELECT 1 FROM ocr_service.provider_executions e WHERE e.request_id=j.request_id
                                AND e.generation=j.generation AND e.requires_review)))
            """))
        await using (var reader = await select.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) candidates.Add((reader.GetString(0), reader.GetString(1)));
        var count = 0;
        foreach (var candidate in candidates)
        {
            var version = Decode(candidate.Protected);
            if (version.Key.Length == 0) continue;
            version.Key = "";
            await using var update = PostgresDatabase.Command(connection, transaction,
                "UPDATE ocr_service.azure_policies SET protected_configuration=@data WHERE digest=@digest",
                ("data", protector.Protect(JsonSerializer.Serialize(version))), ("digest", candidate.Digest));
            await update.ExecuteNonQueryAsync(token);
            count++;
        }
        return count;
    }, ct);

    public static CloudManifest Verify(Version version, string digest) =>
        CloudManifest.LoadBytes(version.Manifest, digest, version.Azure, version.Documents, version.Execution);
    private Version Decode(string value) => JsonSerializer.Deserialize<Version>(protector.Unprotect(value)) ?? throw new InvalidDataException();
}
