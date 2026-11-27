using OcrEventContracts = PaperlessAcl.Contracts.G5Contracts;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OcrService.Application.Artifacts;
using OcrService.Application.Configuration;
using OcrService.Infrastructure.Artifacts;
using OcrService.Infrastructure.Contracts;
using PaperlessAcl.Contracts;

namespace OcrService.EventContract.Tests;

// I4 (D07 shared local volume, minimal holds): the service reads ACL-staged input and writes
// immutable outputs under its own holds. The layout is shared with documents/ocr_artifacts.py.
[SupportedOSPlatform("linux")]
public sealed class FileSystemArtifactStoreTests : IDisposable
{
    private static readonly byte[] Pdf = "%PDF-1.7\nsynthetic I4 fixture\n%%EOF\n"u8.ToArray();
    private readonly string root = Directory.CreateTempSubdirectory("i4-artifacts-").FullName;
    private readonly Guid request = Guid.NewGuid();
    private readonly FileSystemArtifactStore store;
    private readonly CancellationToken ct = CancellationToken.None;

    public FileSystemArtifactStoreTests()
    {
        var contracts = Path.Combine(FindServiceRoot(), "contracts");
        var catalog = CanonicalCatalog.Verify(contracts);
        using var vectors = JsonDocument.Parse(File.ReadAllText(Path.Combine(catalog, "vectors", "g5.v2.json")));
        store = new FileSystemArtifactStore(new ArtifactStorageOptions { Enabled = true, Root = root },
            new OcrEventContracts(catalog, vectors.RootElement.GetProperty("engine_digest").GetString()!));
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Directory.Delete(root, true);
    }

    private string Rid => request.ToString();
    private string Control => Path.Combine(root, "ocr-control", Rid);

    // Mirrors ArtifactVolume.stage_input on the ACL side.
    private JsonElement StageInput(byte[] content, string holder = "acl-obligation")
    {
        Directory.CreateDirectory(Path.Combine(Control, "holds"));
        WriteHold(holder, "acl_obligation", false);
        var id = Guid.NewGuid().ToString();
        var folder = Path.Combine(root, "ocr", Rid, "processing_input");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, id), content);
        return Descriptor(id, "processing_input", "application/pdf", content);
    }

    private void WriteHold(string holder, string role, bool released) =>
        File.WriteAllText(Path.Combine(Control, "holds", holder + ".json"),
            JsonSerializer.Serialize(new { holder_id = holder, role, released }));

    private static JsonElement Descriptor(string id, string role, string media, byte[] content) =>
        JsonSerializer.SerializeToElement(new
        {
            artifact_id = id, role, media_type = media, byte_length = content.Length,
            digest = Convert.ToHexStringLower(SHA256.HashData(content))
        });

    private static JsonElement With(JsonElement descriptor, string key, JsonNode? value)
    {
        var node = JsonNode.Parse(descriptor.GetRawText())!.AsObject();
        node[key] = value;
        return JsonSerializer.SerializeToElement(node);
    }

    private JsonObject Hold(string holder) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(Control, "holds", holder + ".json")))!.AsObject();

    private async Task<string> Code(Func<Task> action) => (await Assert.ThrowsAsync<ArtifactException>(action)).Code;

    [Fact]
    public async Task GeneralArtifactAdmissionUsesEngineInputBudgetWithoutChangingFrozenLimit()
    {
        var bytes = new byte[10_485_761];
        var input = StageInput(bytes);
        await store.AcquireHoldAsync(request, "svc-job", ArtifactHoldRole.ServiceProcessing, ct);
        var catalog = Path.Combine(FindServiceRoot(), "contracts", "catalog");
        FileSystemArtifactStore General(int maximum) => new(new ArtifactStorageOptions { Root = root },
            new OcrEventContracts(catalog, new string('a', 64)),
            new EngineOptions { Profile = OcrExecutionProfile.General, MaximumInputBytes = maximum });
        Assert.Equal(bytes, await General(bytes.Length).ReadInputAsync(request, input, "svc-job", ct));
        Assert.Equal("ARTIFACT_SIZE", await Code(() => General(bytes.Length - 1).ReadInputAsync(request, input, "svc-job", ct)));
        Assert.Equal("ARTIFACT_SIZE", await Code(() => store.ReadInputAsync(request, input, "svc-job", ct)));
        Assert.Equal("HOLD_REQUIRED", await Code(() => General(bytes.Length).ReadInputAsync(request, input, "acl-obligation", ct)));
        var corrupt = With(input, "digest", new string('0', 64));
        Assert.Equal("ARTIFACT_INTEGRITY", await Code(() => General(bytes.Length).ReadInputAsync(request, corrupt, "svc-job", ct)));
    }

    [Fact]
    public async Task DocumentJpegArtifactUsesItsSavedSchemaAndRetainsHoldAndDigestChecks()
    {
        using var vector = JsonDocument.Parse(File.ReadAllText(Path.Combine(FindServiceRoot(), "contracts/catalog/vectors/g5.v4.json")));
        var bytes = Convert.FromBase64String(vector.RootElement.GetProperty("input_content_base64").GetString()!);
        var input = With(StageInput(bytes), "media_type", "image/jpeg");
        await store.AcquireHoldAsync(request, "svc-job", ArtifactHoldRole.ServiceProcessing, ct);
        Assert.Equal(bytes, await store.ReadInputAsync(request, input, "svc-job", OcrEventContracts.DocumentSchemaId, ct));
        var corrupt = With(input, "digest", new string('0', 64));
        Assert.Equal("ARTIFACT_INTEGRITY", await Code(() => store.ReadInputAsync(request, corrupt, "svc-job", OcrEventContracts.DocumentSchemaId, ct)));
        await store.ReleaseHoldAsync(request, "svc-job", ct);
        Assert.Equal("HOLD_REQUIRED", await Code(() => store.ReadInputAsync(request, input, "svc-job", OcrEventContracts.DocumentSchemaId, ct)));
    }

    [Fact]
    public async Task Reads_staged_input_only_under_a_live_processing_hold()
    {
        var input = StageInput(Pdf);
        Assert.Equal("HOLD_REQUIRED", await Code(() => store.ReadInputAsync(request, input, "svc-job", ct)));

        await store.AcquireHoldAsync(request, "svc-job", ArtifactHoldRole.ServiceProcessing, ct);
        await store.AcquireHoldAsync(request, "svc-job", ArtifactHoldRole.ServiceProcessing, ct);
        Assert.Equal(Pdf, await store.ReadInputAsync(request, input, "svc-job", ct));

        await store.ReleaseHoldAsync(request, "svc-job", ct);
        await store.ReleaseHoldAsync(request, "svc-job", ct);
        Assert.True(Hold("svc-job")["released"]!.GetValue<bool>());
        Assert.Equal("HOLD_REQUIRED", await Code(() => store.ReadInputAsync(request, input, "svc-job", ct)));
    }

    [Fact]
    public async Task Service_cannot_create_namespaces_or_use_acl_or_mismatched_holds()
    {
        Assert.Equal("NAMESPACE_MISSING",
            await Code(() => store.AcquireHoldAsync(request, "svc-job", ArtifactHoldRole.ServiceProcessing, ct)));
        Assert.False(Directory.Exists(Control));

        var input = StageInput(Pdf);
        Assert.Equal("HOLD_REQUIRED", await Code(() => store.ReadInputAsync(request, input, "acl-obligation", ct)));
        await store.AcquireHoldAsync(request, "svc-job", ArtifactHoldRole.ServiceProducer, ct);
        Assert.Equal("HOLD_CONFLICT",
            await Code(() => store.AcquireHoldAsync(request, "svc-job", ArtifactHoldRole.ServiceProcessing, ct)));
        Assert.Equal("HOLD_REQUIRED", await Code(() => store.ReadInputAsync(request, input, "svc-job", ct)));
        Assert.Equal("HOLD_UNKNOWN", await Code(() => store.ReleaseHoldAsync(request, "missing", ct)));
        Assert.Equal("ARTIFACT_IDENTITY",
            await Code(() => store.AcquireHoldAsync(request, "../acl-obligation", ArtifactHoldRole.ServiceProcessing, ct)));
    }

    [Fact]
    public async Task Closed_namespace_rejects_new_holds_and_leaves_them_released()
    {
        StageInput(Pdf);
        File.WriteAllBytes(Path.Combine(Control, "closed"), []);
        Assert.Equal("NAMESPACE_CLOSED",
            await Code(() => store.AcquireHoldAsync(request, "svc-job", ArtifactHoldRole.ServiceProcessing, ct)));
        Assert.True(Hold("svc-job")["released"]!.GetValue<bool>());
    }

    public static TheoryData<string, JsonNode?, string> InvalidInputs => new()
    {
        { "digest", new string('0', 64), "ARTIFACT_INTEGRITY" },
        { "byte_length", 3, "ARTIFACT_INTEGRITY" },
        { "role", "text", "ARTIFACT_ROLE" },
        { "artifact_id", "../../etc/passwd", "ARTIFACT_IDENTITY" },
        { "artifact_id", "0F8FAD5B-D9CB-469F-A165-70867728950E", "ARTIFACT_IDENTITY" },
        { "byte_length", 10_485_761, "ARTIFACT_SIZE" },
        { "media_type", "text/plain", "SCHEMA_INVALID" },
    };

    [Theory]
    [MemberData(nameof(InvalidInputs))]
    public async Task Rejects_invalid_input_descriptors_and_bytes(string key, JsonNode? value, string code)
    {
        var input = With(StageInput(Pdf), key, value);
        await store.AcquireHoldAsync(request, "svc-job", ArtifactHoldRole.ServiceProcessing, ct);
        var error = await Assert.ThrowsAsync<ArtifactException>(() => store.ReadInputAsync(request, input, "svc-job", ct));
        Assert.Equal(code, error.Code);
        Assert.False(error.Retryable);
    }

    [Fact]
    public async Task Rejects_missing_and_linked_input()
    {
        var input = StageInput(Pdf);
        await store.AcquireHoldAsync(request, "svc-job", ArtifactHoldRole.ServiceProcessing, ct);
        var blob = Path.Combine(root, "ocr", Rid, "processing_input", input.GetProperty("artifact_id").GetString()!);
        File.Delete(blob);
        Assert.Equal("ARTIFACT_MISSING", await Code(() => store.ReadInputAsync(request, input, "svc-job", ct)));
        var outside = Path.Combine(root, "outside.pdf");
        File.WriteAllBytes(outside, Pdf);
        File.CreateSymbolicLink(blob, outside);
        Assert.Equal("ARTIFACT_LINK", await Code(() => store.ReadInputAsync(request, input, "svc-job", ct)));
    }

    [Fact]
    public async Task Writes_immutable_contract_valid_outputs_under_a_producer_hold()
    {
        StageInput(Pdf);
        Assert.Equal("HOLD_REQUIRED",
            await Code(() => store.WriteOutputAsync(request, "text", "abc"u8.ToArray(), "svc-out", ct)));
        await store.AcquireHoldAsync(request, "svc-out", ArtifactHoldRole.ServiceProducer, ct);

        var archive = await store.WriteOutputAsync(request, "working_archive", Pdf, "svc-out", ct);
        var text = await store.WriteOutputAsync(request, "text", ""u8.ToArray(), "svc-out", ct);

        foreach (var (descriptor, content) in new[] { (archive, Pdf), (text, Array.Empty<byte>()) })
        {
            var role = descriptor.GetProperty("role").GetString()!;
            var path = Path.Combine(root, "ocr", Rid, role, descriptor.GetProperty("artifact_id").GetString()!);
            Assert.Equal(content, File.ReadAllBytes(path));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.GroupRead, File.GetUnixFileMode(path));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, ".*"));
        }
        Assert.Equal("text/plain", text.GetProperty("media_type").GetString());
        Assert.Equal(0, text.GetProperty("byte_length").GetInt64());
    }

    public static TheoryData<string, byte[], string> InvalidOutputs => new()
    {
        { "processing_input", Pdf, "ARTIFACT_ROLE" },
        { "working_archive", [], "SCHEMA_INVALID" },
        { "text", [0xff, 0xfe], "TEXT_ENCODING" },
        { "text", "a\0b"u8.ToArray(), "TEXT_NUL" },
    };

    [Theory]
    [MemberData(nameof(InvalidOutputs))]
    public async Task Rejects_invalid_outputs_before_writing(string role, byte[] content, string code)
    {
        StageInput(Pdf);
        await store.AcquireHoldAsync(request, "svc-out", ArtifactHoldRole.ServiceProducer, ct);
        Assert.Equal(code, await Code(() => store.WriteOutputAsync(request, role, content, "svc-out", ct)));
        var folder = Path.Combine(root, "ocr", Rid, role);
        var staged = role == "processing_input" ? 1 : 0;
        Assert.Equal(staged, Directory.Exists(folder) ? Directory.GetFileSystemEntries(folder).Length : 0);
    }

    [Fact]
    public async Task Output_role_directories_are_group_deletable_and_namespace_is_acl_owned()
    {
        Directory.CreateDirectory(Path.Combine(Control, "holds"));
        await store.AcquireHoldAsync(request, "svc-out", ArtifactHoldRole.ServiceProducer, ct);
        Assert.Equal("NAMESPACE_MISSING", await Code(() => store.WriteOutputAsync(request, "text", "a"u8.ToArray(), "svc-out", ct)));
        Assert.False(Directory.Exists(Path.Combine(root, "ocr", Rid)));

        StageInput(Pdf);
        var previous = UmaskForTest(Convert.ToUInt32("077", 8));
        try { await store.WriteOutputAsync(request, "text", "a"u8.ToArray(), "svc-out", ct); }
        finally { UmaskForTest(previous); }
        var all = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute;
        Assert.Equal(all, File.GetUnixFileMode(Path.Combine(root, "ocr", Rid, "text")));
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "umask")]
    private static extern uint UmaskForTest(uint mask);

    [Fact]
    public async Task Processing_hold_cannot_write_outputs()
    {
        StageInput(Pdf);
        await store.AcquireHoldAsync(request, "svc-job", ArtifactHoldRole.ServiceProcessing, ct);
        Assert.Equal("HOLD_REQUIRED", await Code(() => store.WriteOutputAsync(request, "text", "a"u8.ToArray(), "svc-job", ct)));
    }

    [Fact]
    public async Task Storage_unavailability_is_retryable_and_cancellation_propagates()
    {
        var input = StageInput(Pdf);
        await store.AcquireHoldAsync(request, "svc-job", ArtifactHoldRole.ServiceProcessing, ct);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ReadInputAsync(request, input, "svc-job", cancelled.Token));

        var blob = Path.Combine(root, "ocr", Rid, "processing_input", input.GetProperty("artifact_id").GetString()!);
        File.SetUnixFileMode(blob, UnixFileMode.None);
        var error = await Assert.ThrowsAsync<ArtifactException>(() => store.ReadInputAsync(request, input, "svc-job", ct));
        Assert.Equal(("ARTIFACT_STORAGE_UNAVAILABLE", true), (error.Code, error.Retryable));
    }

    [Theory]
    [InlineData("relative/root")]
    [InlineData("/")]
    [InlineData("/definitely/missing/i4-root")]
    public void Options_require_an_existing_absolute_non_root_directory(string value) =>
        Assert.False(new ArtifactStorageOptions { Enabled = true, Root = value }.IsValid());

    [Fact]
    public void Options_accept_existing_directory_and_disabled_default()
    {
        Assert.True(new ArtifactStorageOptions { Enabled = true, Root = root }.IsValid());
        Assert.False(new ArtifactStorageOptions().Enabled);
    }

    private static string FindServiceRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "OcrService.sln"))) return dir.FullName;
        throw new InvalidOperationException("Service root not found.");
    }
}
