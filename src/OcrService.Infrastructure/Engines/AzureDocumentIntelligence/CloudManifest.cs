using OcrEventContracts = PaperlessAcl.Contracts.G5Contracts;
using System.Security.Cryptography;
using System.Text.Json;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;
using OcrService.Application.Providers;
using OcrService.Infrastructure.Contracts;
using PaperlessAcl.Contracts;

namespace OcrService.Infrastructure.Engines.AzureDocumentIntelligence;

/// <summary>Measured cloud implementation identity checked before provider registration.</summary>
/// <param name="Binding">Immutable provider execution identity.</param>
public sealed record CloudManifest(ProviderExecutionBinding Binding)
{
    /// <summary>Verifies the pinned manifest, configuration, assemblies and document tools and returns the immutable provider binding.</summary>
    /// <param name="policy">Configured provider identity, cloud capability switch and provider allowlist.</param>
    /// <param name="azure">Validated Azure endpoint, resource and request configuration.</param>
    /// <param name="documents">Provider-neutral finite document-processing limits.</param>
    /// <param name="execution">Measured cloud execution controls, scheduling budgets and storage limits.</param>
    /// <returns>The verified measured cloud implementation binding.</returns>
    public static CloudManifest Load(OcrProviderOptions policy, AzureDocumentIntelligenceOptions azure,
        DocumentProcessingOptions documents, CloudExecutionOptions execution)
    {
        if (!Path.IsPathFullyQualified(policy.PolicyManifestPath) || new FileInfo(policy.PolicyManifestPath) is not { Exists: true, LinkTarget: null, Length: > 0 and <= 1_048_576 })
            throw new InvalidDataException("Cloud manifest is unavailable.");
        return LoadBytes(File.ReadAllBytes(policy.PolicyManifestPath), policy.PolicyManifestSha256, azure, documents, execution);
    }

    public static CloudManifest LoadBytes(byte[] bytes, string expectedDigest, AzureDocumentIntelligenceOptions azure,
        DocumentProcessingOptions documents, CloudExecutionOptions execution)
    {
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (digest != expectedDigest) throw new InvalidDataException("Cloud manifest integrity mismatch.");
        using var parsed = JsonDocument.Parse(bytes);
        var root = parsed.RootElement;
        if (root.GetProperty("revision").GetInt32() != 1 || root.GetProperty("provider").GetString() != OcrProviderPolicy.AzureDocumentIntelligence ||
            root.GetProperty("api_version").GetString() != azure.ApiVersion || root.GetProperty("model_id").GetString() != azure.ModelId ||
            root.GetProperty("resource_alias").GetString() != azure.ResourceAlias || root.GetProperty("endpoint").GetString() != azure.Endpoint ||
            root.GetProperty("configuration_digest").GetString() != ConfigurationDigest(azure, documents, execution) ||
            root.GetProperty("catalog_digest").GetString() != CanonicalCatalog.PinnedManifestSha256)
            throw new InvalidDataException("Cloud manifest configuration mismatch.");
        if (root.TryGetProperty("credential_revision", out var credentialRevision) && credentialRevision.GetInt32() != execution.CredentialRevision)
            throw new InvalidDataException("Cloud credential revision mismatch.");
        foreach (var assembly in new[] { typeof(CloudManifest).Assembly, typeof(OcrResult).Assembly, typeof(OcrEventContracts).Assembly,
            typeof(Azure.AI.DocumentIntelligence.DocumentIntelligenceClient).Assembly })
            if (root.GetProperty("assemblies").GetProperty(assembly.GetName().Name!).GetString() != Hash(assembly.Location))
                throw new InvalidDataException("Cloud assembly integrity mismatch.");
        foreach (var path in Tools(documents))
            if (root.GetProperty("files").GetProperty(path).GetString() != Hash(path)) throw new InvalidDataException("Cloud document utility integrity mismatch.");
        return new(new ProviderExecutionBinding(new(OcrProviderPolicy.AzureDocumentIntelligence, 1, digest, digest), azure.ResourceAlias, azure.ModelId, azure.ApiVersion));
    }

    /// <summary>Hashes the non-secret execution settings used to bind requests to the measured implementation.</summary>
    /// <param name="azure">Validated Azure endpoint, resource and request configuration.</param>
    /// <param name="documents">Provider-neutral finite document-processing limits.</param>
    /// <param name="execution">Measured cloud execution controls, scheduling budgets and storage limits.</param>
    /// <returns>The canonical SHA-256 identity of the measured non-secret cloud execution configuration.</returns>
    public static string ConfigurationDigest(AzureDocumentIntelligenceOptions azure, DocumentProcessingOptions documents, CloudExecutionOptions execution) =>
        JsonCanonicalization.Digest(JsonSerializer.Serialize(new { azure.Endpoint, azure.ResourceAlias, azure.ModelId, azure.ApiVersion,
            azure.SubmissionTimeoutSeconds, azure.RequestTimeoutSeconds, azure.MaximumExecutionSeconds, documents,
            execution.PricingTier, execution.MaximumSubmissionAttempts, execution.MaximumStatusCalls, execution.MaximumReadFailures,
            execution.MaximumJsonBytes, execution.PollIntervalSeconds, execution.InitialBackoffSeconds, execution.MaximumBackoffSeconds,
            execution.ReservationBytes, execution.MaximumInFlightOperations, execution.SubmissionIntervalSeconds, execution.ReadIntervalSeconds }));

    /// <summary>Serializes implementation/configuration measurements without reading credentials or making provider requests.</summary>
    /// <param name="azure">Validated Azure endpoint, resource and request configuration.</param>
    /// <param name="documents">Provider-neutral finite document-processing limits.</param>
    /// <param name="execution">Measured cloud execution controls, scheduling budgets and storage limits.</param>
    /// <returns>The exact bounded artifact, rendition or checkpoint bytes produced or verified by this boundary.</returns>
    public static byte[] Measure(AzureDocumentIntelligenceOptions azure, DocumentProcessingOptions documents, CloudExecutionOptions execution) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            revision = 1, provider = OcrProviderPolicy.AzureDocumentIntelligence, api_version = azure.ApiVersion,
            model_id = azure.ModelId, resource_alias = azure.ResourceAlias, endpoint = azure.Endpoint,
            configuration_digest = ConfigurationDigest(azure, documents, execution), catalog_digest = CanonicalCatalog.PinnedManifestSha256,
            assemblies = new[] { typeof(CloudManifest).Assembly, typeof(OcrResult).Assembly, typeof(OcrEventContracts).Assembly,
                typeof(Azure.AI.DocumentIntelligence.DocumentIntelligenceClient).Assembly }.ToDictionary(a => a.GetName().Name!, a => Hash(a.Location)),
            files = Tools(documents).Distinct(StringComparer.Ordinal).ToDictionary(p => p, Hash)
        }, new JsonSerializerOptions { WriteIndented = true });

    /// <summary>Enumerates utility executables, scripts, locks and optional PDF/A dependencies included in measurement.</summary>
    /// <param name="d">Document utility configuration included in implementation measurement.</param>
    /// <returns>The ordered individual process arguments or measured utility paths required by this operation.</returns>
    public static IReadOnlyList<string> Tools(DocumentProcessingOptions d)
    {
        List<string> files = [d.PythonExecutable, d.ProcessSessionExecutable,
        d.PdfValidationExecutable, d.PdfTextExecutable, d.PdfRasterExecutable, d.ExtractionScript, d.ImagePreparationScript,
        Path.Combine(Path.GetDirectoryName(d.ImagePreparationScript)!, "prepare_image.py"), d.PdfAssemblyScript,
        Path.Combine(d.ContractsRoot, "cloud-document-requirements.txt"), Path.Combine(d.ContractsRoot, "cloud-runtime-dependencies.json")];
        if (File.Exists(d.PdfAValidatorExecutable))
        {
            files.Add(d.PdfAValidatorExecutable);
            files.Add("/opt/verapdf/verapdf");
            files.AddRange(Directory.GetFiles("/opt/verapdf/bin", "*.jar"));
            files.Add("/usr/bin/java");
        }
        return files;
    }
    /// <summary>Computes a lowercase SHA-256 digest from the specified file.</summary>
    /// <param name="path">Private file path read or measured by this operation.</param>
    /// <returns>The lowercase SHA-256 identity of the measured file.</returns>
    public static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
}
