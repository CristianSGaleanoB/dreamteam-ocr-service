using OcrEventContracts = PaperlessAcl.Contracts.G5Contracts;
using System.Security.Cryptography;
using System.Text.Json;
using OcrService.Application.Configuration;
using OcrService.Application.Jobs;
using OcrService.Application.Providers;
using PaperlessAcl.Contracts;

namespace OcrService.Infrastructure.Artifacts;

/// <summary>Rechecks immutable public outputs before private checkpoint retention can end.
/// The store separately proves the terminal job/outbox binding, elapsed retention and absence of review holds.</summary>
/// <param name="options">Shared artifact root and filesystem access limits.</param>
/// <param name="contracts">Validated event-contract boundary.</param>
/// <param name="documents">Provider-neutral finite document-processing limits.</param>
public sealed class CloudCheckpointCleanupVerifier(ArtifactStorageOptions options, OcrEventContracts contracts,
    DocumentProcessingOptions documents) : IProviderCheckpointCleanupVerifier
{
    /// <summary>Rechecks the terminal cloud identity and public output digests, returning false when proof is missing or invalid.</summary>
    /// <param name="job">Exact durable request identifier and attempt generation.</param>
    /// <param name="outcomeBody">Retained terminal envelope whose binding is verified before use.</param>
    /// <param name="payloads">Digest/length descriptors for retained private checkpoint payloads.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding true only when the required positive terminal artifact proof succeeds.</returns>
    public async Task<bool> VerifyAsync(JobKey job, string outcomeBody, IReadOnlyList<ProviderPayloadDescriptor> payloads,
        CancellationToken cancellationToken)
    {
        try
        {
            using var parsed = JsonDocument.Parse(contracts.Read(outcomeBody));
            var outcome = parsed.RootElement;
            if (outcome.GetProperty("schema_id").GetString() != OcrEventContracts.CloudSchemaId ||
                outcome.GetProperty("request_id").GetGuid() != job.RequestId ||
                outcome.GetProperty("attempt_generation").GetInt64() != job.Generation) return false;
            var type = outcome.GetProperty("event_type").GetString();
            if (type == "OcrFailed") return true;
            if (type != "OcrCompleted") return false;
            var payload = outcome.GetProperty("payload");
            if (!await VerifyArtifact(payload.GetProperty("text").GetProperty("artifact"), "text", documents.MaximumTextBytes)) return false;
            var archive = payload.GetProperty("archive");
            return !archive.GetProperty("present").GetBoolean() ||
                await VerifyArtifact(archive.GetProperty("artifact"), "working_archive", documents.MaximumPdfBytes);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ContractException or
            KeyNotFoundException or InvalidOperationException or FormatException)
        { return false; }

        // Checks a public output role, canonical ID, finite length, non-link path and streamed SHA-256 digest.
        async Task<bool> VerifyArtifact(JsonElement descriptor, string role, int maximum)
        {
            if (descriptor.GetProperty("role").GetString() != role ||
                !Guid.TryParseExact(descriptor.GetProperty("artifact_id").GetString(), "D", out var artifactId)) return false;
            var length = descriptor.GetProperty("byte_length").GetInt64();
            if (length < 0 || length > maximum) return false;
            var folder = new DirectoryInfo(Path.Combine(options.Root, "ocr", job.RequestId.ToString(), role));
            for (var current = folder; current is not null; current = current.Parent)
                if (current.LinkTarget is not null) return false;
            var info = new FileInfo(Path.Combine(folder.FullName, artifactId.ToString()));
            if (!info.Exists || info.LinkTarget is not null || info.Length != length) return false;
            await using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length != length) return false;
            var hash = await SHA256.HashDataAsync(stream, cancellationToken);
            return stream.Position == length && stream.Length == length &&
                Convert.ToHexStringLower(hash) == descriptor.GetProperty("digest").GetString();
        }
    }
}
