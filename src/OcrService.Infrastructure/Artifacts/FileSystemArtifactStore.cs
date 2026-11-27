using OcrEventContracts = PaperlessAcl.Contracts.G5Contracts;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using OcrService.Application.Artifacts;
using OcrService.Application.Configuration;
using PaperlessAcl.Contracts;

namespace OcrService.Infrastructure.Artifacts;

/// <summary>Shared-volume adapter (D07). Layout, hold files and markers are shared with the legacy helper
/// <c>documents/ocr_artifacts.py</c>:
/// <c>ocr/&lt;request&gt;/&lt;role&gt;/&lt;artifact&gt;</c> blobs and <c>ocr-control/&lt;request&gt;/holds/&lt;holder&gt;.json</c>.
/// Each holder rewrites only its own hold file; a hold is written before the <c>closed</c> marker is
/// checked, and the ACL sweeper closes before rechecking holds, so one side always observes the other.</summary>
/// <param name="options">Shared artifact root and filesystem access limits.</param>
/// <param name="contracts">Validated event-contract boundary.</param>
/// <param name="engineOptions">Local profile and finite execution limits.</param>
/// <param name="documentOptions">Optional provider-neutral General document limits used by cloud-capable artifact access.</param>
public sealed partial class FileSystemArtifactStore(ArtifactStorageOptions options, OcrEventContracts contracts,
    EngineOptions? engineOptions = null, DocumentProcessingOptions? documentOptions = null) : IArtifactStore
{
    /// <summary>Whether input bounds follow General document rather than frozen synthetic admission.</summary>
    private readonly bool generalInput = documentOptions is not null || engineOptions?.Profile == OcrExecutionProfile.General;
    /// <summary>Finite input byte bound selected by the composed execution profile.</summary>
    private readonly int maximumInputBytes = documentOptions?.MaximumInputBytes ?? (engineOptions?.Profile == OcrExecutionProfile.General
        ? engineOptions.MaximumInputBytes : 10_485_760);
    /// <summary>Published output mode allowing service owner and shared ACL group reads.</summary>
    private const UnixFileMode ReadOnly = UnixFileMode.UserRead | UnixFileMode.GroupRead;
    /// <summary>Existing shared-volume root; namespace creation/deletion remains legacy-side.</summary>
    private readonly string root = options.Root;

    /// <summary>Pattern restricting caller-owned hold identifiers to bounded path-safe names.</summary>
    /// <returns>The compiled expression for the documented closed syntax.</returns>
    [GeneratedRegex("\\A[a-z0-9][a-z0-9._-]{0,127}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex HolderPattern();

    /// <summary>Publishes or renews a role-bound hold before checking namespace closure, releasing it if cleanup already closed admission.</summary>
    /// <param name="requestId">Stable request identifier retained across delivery and recovery.</param>
    /// <param name="holderId">Caller-owned live artifact hold identifier.</param>
    /// <param name="role">Artifact role allowed by this boundary.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    public async Task AcquireHoldAsync(Guid requestId, string holderId, ArtifactHoldRole role, CancellationToken cancellationToken)
    {
        var path = HoldPath(requestId, holderId);
        var roleName = RoleName(role);
        await Guard(async () =>
        {
            if (!Directory.Exists(Path.GetDirectoryName(path))) throw new ArtifactException("NAMESPACE_MISSING");
            if (!await WriteHoldAsync(path, holderId, roleName, released: false, exclusive: true, cancellationToken))
            {
                var existing = await ReadHoldAsync(path, cancellationToken);
                if (existing.Role != roleName) throw new ArtifactException("HOLD_CONFLICT");
                if (existing.Released)
                    await WriteHoldAsync(path, holderId, roleName, released: false, exclusive: false, cancellationToken);
            }
            if (File.Exists(Path.Combine(Control(requestId), "closed")))
            {
                await WriteHoldAsync(path, holderId, roleName, released: true, exclusive: false, cancellationToken);
                throw new ArtifactException("NAMESPACE_CLOSED");
            }
        });
    }

    /// <summary>Marks the caller's known hold released without deleting artifact bytes.</summary>
    /// <param name="requestId">Stable request identifier retained across delivery and recovery.</param>
    /// <param name="holderId">Caller-owned live artifact hold identifier.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    public Task ReleaseHoldAsync(Guid requestId, string holderId, CancellationToken cancellationToken)
    {
        var path = HoldPath(requestId, holderId);
        return Guard(async () =>
        {
            Hold existing;
            try { existing = await ReadHoldAsync(path, cancellationToken); }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            { throw new ArtifactException("HOLD_UNKNOWN"); }
            if (!existing.Released)
                await WriteHoldAsync(path, holderId, existing.Role, released: true, exclusive: false, cancellationToken);
        });
    }

    /// <summary>Requires a live processing hold and verifies staged bytes against the schema-specific descriptor.</summary>
    /// <param name="requestId">Stable request identifier retained across delivery and recovery.</param>
    /// <param name="inputArtifact">Validated staged-input descriptor from the request.</param>
    /// <param name="holderId">Caller-owned live artifact hold identifier.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the exact bounded artifact, rendition or checkpoint bytes produced or verified by this boundary.</returns>
    public Task<byte[]> ReadInputAsync(Guid requestId, JsonElement inputArtifact, string holderId, CancellationToken cancellationToken) =>
        ReadInputAsync(requestId, inputArtifact, holderId, generalInput ? OcrEventContracts.GeneralSchemaId : OcrEventContracts.SchemaId, cancellationToken);

    /// <summary>Requires a live processing hold and verifies staged bytes against the schema-specific descriptor.</summary>
    /// <param name="requestId">Stable request identifier retained across delivery and recovery.</param>
    /// <param name="inputArtifact">Validated staged-input descriptor from the request.</param>
    /// <param name="holderId">Caller-owned live artifact hold identifier.</param>
    /// <param name="schemaId">Accepted event schema selecting the descriptor rules.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the exact bounded artifact, rendition or checkpoint bytes produced or verified by this boundary.</returns>
    public async Task<byte[]> ReadInputAsync(Guid requestId, JsonElement inputArtifact, string holderId, string schemaId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Text(inputArtifact, "role") != "processing_input") throw new ArtifactException("ARTIFACT_ROLE");
        var artifactId = CanonicalId(Text(inputArtifact, "artifact_id"));
        if (!inputArtifact.TryGetProperty("byte_length", out var length) || length.ValueKind != JsonValueKind.Number ||
            !length.TryGetInt64(out var declared) || declared < 1 || declared > maximumInputBytes)
            throw new ArtifactException("ARTIFACT_SIZE");
        var path = Path.Combine(root, "ocr", requestId.ToString(), "processing_input", artifactId);
        byte[] content = [];
        await Guard(async () =>
        {
            await RequireHoldAsync(requestId, holderId, ArtifactHoldRole.ServiceProcessing, cancellationToken);
            var info = new FileInfo(path);
            if (info.LinkTarget is not null) throw new ArtifactException("ARTIFACT_LINK");
            if (!info.Exists) throw new ArtifactException("ARTIFACT_MISSING");
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous);
            if (RandomAccess.GetLength(handle) != declared) throw new ArtifactException("ARTIFACT_INTEGRITY");
            content = new byte[declared];
            for (var offset = 0; offset < content.Length;)
            {
                var read = await RandomAccess.ReadAsync(handle, content.AsMemory(offset), offset, cancellationToken);
                if (read == 0) throw new ArtifactException("ARTIFACT_INTEGRITY");
                offset += read;
            }
        });
        Verify(inputArtifact, content, schemaId);
        return content;
    }

    /// <summary>Requires a live producer hold, publishes immutable output bytes and returns a digest-bound descriptor.</summary>
    /// <param name="requestId">Stable request identifier retained across delivery and recovery.</param>
    /// <param name="role">Artifact role allowed by this boundary.</param>
    /// <param name="content">Exact content bytes consumed by this operation.</param>
    /// <param name="holderId">Caller-owned live artifact hold identifier.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the immutable role-bound descriptor after the output has been durably published.</returns>
    public async Task<JsonElement> WriteOutputAsync(Guid requestId, string role, ReadOnlyMemory<byte> content, string holderId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var mediaType = role switch
        {
            "working_archive" => "application/pdf", "text" => "text/plain",
            _ => throw new ArtifactException("ARTIFACT_ROLE")
        };
        var artifactId = Guid.NewGuid().ToString();
        var descriptor = JsonSerializer.SerializeToElement(new
        {
            artifact_id = artifactId, role, media_type = mediaType, byte_length = content.Length,
            digest = Convert.ToHexStringLower(SHA256.HashData(content.Span))
        });
        await Guard(async () =>
        {
            await RequireHoldAsync(requestId, holderId, ArtifactHoldRole.ServiceProducer, cancellationToken);
            Verify(descriptor, content.Span);
            // The ACL creates the request namespace; the service only adds its role directory.
            var request = Path.Combine(root, "ocr", requestId.ToString());
            if (!Directory.Exists(request)) throw new ArtifactException("NAMESPACE_MISSING");
            var folder = Path.Combine(request, role);
            EnsureGroupDeletableDirectory(folder);
            await PublishAsync(Path.Combine(folder, artifactId), content, ReadOnly, exclusive: true, cancellationToken);
        });
        return descriptor;
    }

    /// <summary>D11 file-permission grants: the ACL sweeper shares the group and is the deleter, so
    /// service output directories are 0770 regardless of umask.</summary>
    /// <param name="path">Private file path read or measured by this operation.</param>
    private static void EnsureGroupDeletableDirectory(string path)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        if (Directory.Exists(path)) return;
        Directory.CreateDirectory(path);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute);
    }

    /// <summary>Requires an unreleased caller hold with the exact service role before artifact I/O.</summary>
    /// <param name="requestId">Stable request identifier retained across delivery and recovery.</param>
    /// <param name="holderId">Caller-owned live artifact hold identifier.</param>
    /// <param name="role">Artifact role allowed by this boundary.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    private async Task RequireHoldAsync(Guid requestId, string holderId, ArtifactHoldRole role, CancellationToken cancellationToken)
    {
        try
        {
            var hold = await ReadHoldAsync(HoldPath(requestId, holderId), cancellationToken);
            if (!hold.Released && hold.Role == RoleName(role)) return;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
        throw new ArtifactException("HOLD_REQUIRED");
    }

    /// <summary>Applies canonical descriptor validation and maps contract failures to stable artifact errors.</summary>
    /// <param name="descriptor">Digest-bound artifact descriptor to validate against stored bytes.</param>
    /// <param name="content">Exact content bytes consumed by this operation.</param>
    /// <param name="schema">Accepted event schema selecting artifact validation.</param>
    private void Verify(JsonElement descriptor, ReadOnlySpan<byte> content, string schema = OcrEventContracts.SchemaId)
    {
        try { contracts.VerifyArtifact(descriptor, content, schema); }
        catch (ContractException error) { throw new ArtifactException(error.Code, innerException: error); }
    }

    /// <summary>Maps storage-level faults to one retryable code without exposing paths.</summary>
    /// <param name="action">Artifact filesystem operation whose expected failures are mapped to stable artifact codes.</param>
    private static async Task Guard(Func<Task> action)
    {
        try { await action(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new ArtifactException("ARTIFACT_STORAGE_UNAVAILABLE", retryable: true, error);
        }
    }

    /// <summary>Builds the request control-directory path beneath the shared root.</summary>
    /// <param name="requestId">Stable request identifier retained across delivery and recovery.</param>
    /// <returns>The request control-directory path under the configured shared root.</returns>
    private string Control(Guid requestId) => Path.Combine(root, "ocr-control", requestId.ToString());

    /// <summary>Validates the hold identifier before building its control-file path.</summary>
    /// <param name="requestId">Stable request identifier retained across delivery and recovery.</param>
    /// <param name="holderId">Caller-owned live artifact hold identifier.</param>
    /// <returns>The validated caller hold-file path.</returns>
    private string HoldPath(Guid requestId, string holderId)
    {
        if (holderId is null || !HolderPattern().IsMatch(holderId)) throw new ArtifactException("ARTIFACT_IDENTITY");
        return Path.Combine(Control(requestId), "holds", holderId + ".json");
    }

    /// <summary>Maps only service-owned hold roles to their shared-volume names.</summary>
    /// <param name="role">Artifact role allowed by this boundary.</param>
    /// <returns>The shared-volume spelling for a service-owned hold role.</returns>
    private static string RoleName(ArtifactHoldRole role) => role switch
    {
        ArtifactHoldRole.ServiceProcessing => "service_processing",
        ArtifactHoldRole.ServiceProducer => "service_producer",
        _ => throw new ArgumentOutOfRangeException(nameof(role))
    };

    /// <summary>Reads an optional string descriptor field without coercion.</summary>
    /// <param name="value">Artifact descriptor object containing an optional string property.</param>
    /// <param name="name">Artifact descriptor string-property name.</param>
    /// <returns>The optional string field or extracted text; invalid shape follows this adapter's rejection policy.</returns>
    private static string? Text(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) &&
        property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    /// <summary>Requires the canonical lowercase hyphenated artifact GUID representation.</summary>
    /// <param name="value">Artifact request identifier requiring canonical GUID spelling.</param>
    /// <returns>The canonical lowercase hyphenated GUID representation, or an exception for invalid identity.</returns>
    private static string CanonicalId(string? value) =>
        value is not null && Guid.TryParseExact(value, "D", out var id) && id.ToString() == value
            ? value : throw new ArtifactException("ARTIFACT_IDENTITY");

    /// <summary>Minimal role and release state read from a caller-owned hold file.</summary>
    /// <param name="Role">Service hold role recorded in its control file.</param>
    /// <param name="Released">Whether the hold is no longer active.</param>
    private sealed record Hold(string Role, bool Released);

    /// <summary>Reads the existing hold role and released flag from its control file.</summary>
    /// <param name="path">Private file path read or measured by this operation.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the stored role and released state of the caller-owned hold.</returns>
    private static async Task<Hold> ReadHoldAsync(string path, CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(path, cancellationToken));
        return new Hold(document.RootElement.GetProperty("role").GetString()!,
            document.RootElement.GetProperty("released").GetBoolean());
    }

    /// <summary>Returns false when an exclusive create found an existing hold.</summary>
    /// <param name="path">Private file path read or measured by this operation.</param>
    /// <param name="holderId">Caller-owned live artifact hold identifier.</param>
    /// <param name="role">Artifact role allowed by this boundary.</param>
    /// <param name="released">Whether the caller's hold has completed its work.</param>
    /// <param name="exclusive">Whether publication must fail rather than overwrite an existing target.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding true after hold publication; false when exclusive creation finds an existing target.</returns>
    private static async Task<bool> WriteHoldAsync(string path, string holderId, string role, bool released, bool exclusive,
        CancellationToken cancellationToken)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(new { holder_id = holderId, released, role });
        try
        {
            await PublishAsync(path, data, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead,
                exclusive, cancellationToken);
            return true;
        }
        catch (IOException) when (exclusive && File.Exists(path)) { return false; }
    }

    /// <summary>Writes durably beside the target, then publishes by no-overwrite move (link on Unix) or replace.</summary>
    /// <param name="path">Private file path read or measured by this operation.</param>
    /// <param name="content">Exact content bytes consumed by this operation.</param>
    /// <param name="mode">Unix permissions applied before publishing the private temporary file.</param>
    /// <param name="exclusive">Whether publication must fail rather than overwrite an existing target.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    private static async Task PublishAsync(string path, ReadOnlyMemory<byte> content, UnixFileMode mode, bool exclusive,
        CancellationToken cancellationToken)
    {
        // File modes and link-based no-overwrite publication are the D07 grant mechanism; Linux only.
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporary, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            }))
            {
                await stream.WriteAsync(content, cancellationToken);
                stream.Flush(flushToDisk: true);
            }
            File.SetUnixFileMode(temporary, mode);
            File.Move(temporary, path, overwrite: !exclusive);
        }
        finally { File.Delete(temporary); }
    }
}
