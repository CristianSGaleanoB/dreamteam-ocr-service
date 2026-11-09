using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using OcrService.Infrastructure.Contracts;
using PaperlessAcl.Contracts;

namespace OcrService.EventContract.Tests;

// G-A/SVC-3: the vendored canonical catalog is digest-pinned and verified before use,
// and the service builds without the Paperless-ngx checkout.
public sealed partial class CanonicalCatalogTests
{
    private static readonly string ServiceRoot = FindServiceRoot();
    private static readonly string VendoredContracts = Path.Combine(ServiceRoot, "contracts");

    [Fact]
    public void Vendored_contracts_verify_against_the_pinned_manifest()
    {
        Assert.Equal(Path.Combine(VendoredContracts, "catalog"), CanonicalCatalog.Verify(VendoredContracts));
    }

    [Theory]
    [MemberData(nameof(EventVectors))]
    public void Loaded_catalog_accepts_and_rejects_the_canonical_event_vectors(string id, string instance, bool valid)
    {
        var contracts = CanonicalCatalog.LoadEventContracts(VendoredContracts);

        OcrEvent? accepted = null;
        try { accepted = contracts.Read(instance); }
        catch (ContractException) { }

        Assert.True((accepted is not null) == valid, id);
    }

    public static TheoryData<string, string, bool> EventVectors()
    {
        var data = new TheoryData<string, string, bool>();
        var vectors = JsonNode.Parse(File.ReadAllText(Path.Combine(VendoredContracts, "catalog", "vectors", "events.v1.json")))!;
        foreach (var vector in vectors.AsArray())
        {
            data.Add(vector!["id"]!.GetValue<string>(), vector["instance"]!.ToJsonString(), vector["valid"]!.GetValue<bool>());
        }

        return data;
    }

    [Fact]
    public void Missing_required_schema_is_rejected()
    {
        using var copy = new ContractsCopy();
        File.Delete(copy.PathOf("catalog/ocr-failed.v1.schema.json"));

        AssertRejected(copy, "catalog/ocr-failed.v1.schema.json");
    }

    [Fact]
    public void Removing_a_schema_and_its_manifest_entry_is_rejected_by_the_pin()
    {
        using var copy = new ContractsCopy();
        File.Delete(copy.PathOf("catalog/ocr-failed.v1.schema.json"));
        copy.RewriteManifest(lines => lines.Where(line => !line.EndsWith("catalog/ocr-failed.v1.schema.json", StringComparison.Ordinal)));

        var error = Assert.Throws<InvalidDataException>(() => CanonicalCatalog.Verify(copy.Root));
        Assert.Contains("manifest", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Tampered_schema_is_rejected()
    {
        using var copy = new ContractsCopy();
        File.AppendAllText(copy.PathOf("catalog/ocr-completed.v1.schema.json"), " ");

        AssertRejected(copy, "catalog/ocr-completed.v1.schema.json");
    }

    [Fact]
    public void Tampered_validator_source_is_rejected()
    {
        using var copy = new ContractsCopy();
        File.AppendAllText(copy.PathOf("runtime/EventContracts.cs"), "// changed\n");

        AssertRejected(copy, "runtime/EventContracts.cs");
    }

    [Fact]
    public void Manifest_that_does_not_match_the_pin_is_rejected()
    {
        using var copy = new ContractsCopy();
        File.AppendAllText(copy.PathOf("manifest.sha256"), "\n");

        var error = Assert.Throws<InvalidDataException>(() => CanonicalCatalog.Verify(copy.Root));
        Assert.Contains("manifest", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Invalid_expected_manifest_digest_is_rejected()
    {
        Assert.Throws<InvalidDataException>(() => CanonicalCatalog.Verify(VendoredContracts, new string('0', 64)));
        Assert.Throws<InvalidDataException>(() => CanonicalCatalog.Verify(VendoredContracts, "not-a-digest"));
    }

    [Theory]
    [InlineData("non-hex-digest")]
    [InlineData("short-digest")]
    [InlineData("uppercase-digest")]
    [InlineData("single-space-separator")]
    [InlineData("rooted-path")]
    [InlineData("parent-traversal")]
    [InlineData("backslash-path")]
    [InlineData("outside-scope")]
    [InlineData("duplicate-entry")]
    [InlineData("unsorted-entries")]
    [InlineData("crlf-line-ending")]
    [InlineData("empty-manifest")]
    public void Malformed_manifest_is_rejected_even_when_pinned(string defect)
    {
        using var copy = new ContractsCopy();
        var digest = copy.RewriteManifestText(text => Corrupt(text, defect));

        Assert.Throws<InvalidDataException>(() => CanonicalCatalog.Verify(copy.Root, digest));
    }

    [Fact]
    public void Distribution_without_a_catalog_is_rejected()
    {
        using var copy = new ContractsCopy();
        Directory.Delete(copy.PathOf("catalog"), recursive: true);
        var digest = copy.RewriteManifest(lines => lines.Where(line => line[66..].StartsWith("runtime/", StringComparison.Ordinal)));

        var error = Assert.Throws<InvalidDataException>(() => CanonicalCatalog.Verify(copy.Root, digest));
        Assert.Contains("catalog", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Missing_manifest_is_rejected()
    {
        using var copy = new ContractsCopy();
        File.Delete(copy.PathOf("manifest.sha256"));

        Assert.Throws<InvalidDataException>(() => CanonicalCatalog.Verify(copy.Root));
    }

    [Fact]
    public void Unlisted_catalog_file_is_rejected()
    {
        using var copy = new ContractsCopy();
        File.WriteAllText(copy.PathOf("catalog/extra.v1.schema.json"), "{}");

        AssertRejected(copy, "catalog/extra.v1.schema.json");
    }

    [Fact]
    public void Unlisted_validator_source_is_rejected()
    {
        using var copy = new ContractsCopy();
        File.WriteAllText(copy.PathOf("runtime/Extra.cs"), "namespace PaperlessAcl.Contracts;\n");

        AssertRejected(copy, "runtime/Extra.cs");
    }

    [Fact]
    public void Duplicate_schema_identifier_with_conflicting_content_is_rejected()
    {
        using var copy = new ContractsCopy();
        var original = JsonNode.Parse(File.ReadAllText(copy.PathOf("catalog/ocr-failed.v1.schema.json")))!;
        original["title"] = "conflicting definition";
        var duplicate = "catalog/zz-duplicate.v1.schema.json";
        File.WriteAllText(copy.PathOf(duplicate), original.ToJsonString());
        var digest = copy.RewriteManifest(lines => lines.Append($"{Sha256(copy.PathOf(duplicate))}  {duplicate}"));

        var error = Assert.Throws<InvalidDataException>(() => CanonicalCatalog.Verify(copy.Root, digest));
        Assert.Contains("urn:sd6:ocr:ocr-failed:v1", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_output_of_the_vendored_validator_project_is_ignored()
    {
        using var copy = new ContractsCopy();
        Directory.CreateDirectory(copy.PathOf("runtime/bin/Debug"));
        File.WriteAllText(copy.PathOf("runtime/bin/Debug/PaperlessAcl.Contracts.dll"), "build output");
        Directory.CreateDirectory(copy.PathOf("runtime/obj"));
        File.WriteAllText(copy.PathOf("runtime/obj/project.assets.json"), "{}");

        Assert.Equal(copy.PathOf("catalog"), CanonicalCatalog.Verify(copy.Root));
    }

    private static void AssertRejected(ContractsCopy copy, string relativePath)
    {
        var error = Assert.Throws<InvalidDataException>(() => CanonicalCatalog.Verify(copy.Root));
        Assert.Contains(relativePath, error.Message, StringComparison.Ordinal);
    }

    private static string Corrupt(string manifest, string defect)
    {
        var lines = manifest.TrimEnd('\n').Split('\n');
        var (digest, path) = (lines[0][..64], lines[0][66..]);
        lines[0] = defect switch
        {
            "non-hex-digest" => $"{new string('z', 64)}  {path}",
            "short-digest" => $"{digest[..63]}  {path}",
            "uppercase-digest" => $"{digest.ToUpperInvariant()}  {path}",
            "single-space-separator" => $"{digest} {path}",
            "rooted-path" => $"{digest}  /{path}",
            "parent-traversal" => $"{digest}  catalog/../{path}",
            "backslash-path" => $"{digest}  {path.Replace('/', '\\')}",
            "outside-scope" => $"{digest}  other/{path}",
            _ => lines[0],
        };
        return defect switch
        {
            "duplicate-entry" => string.Join('\n', lines.Prepend(lines[0])) + "\n",
            "unsorted-entries" => string.Join('\n', lines.Reverse()) + "\n",
            "crlf-line-ending" => string.Join("\r\n", lines) + "\r\n",
            "empty-manifest" => "",
            _ => string.Join('\n', lines) + "\n",
        };
    }

    private static string Sha256(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private static bool IsBuildOutput(string path) =>
        path.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj");

    private static string FindServiceRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "OcrService.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("OcrService.sln was not found above the test output.");
    }

    // Disposable copy of the vendored distribution unit (manifest, catalog, validator sources).
    private sealed class ContractsCopy : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ocr-contracts-" + Guid.NewGuid().ToString("N"));

        public ContractsCopy()
        {
            File.Copy(Path.Combine(VendoredContracts, "manifest.sha256"), Path.Combine(Directory.CreateDirectory(Root).FullName, "manifest.sha256"));
            CopyTree(Path.Combine(VendoredContracts, "catalog"), PathOf("catalog"));
            Directory.CreateDirectory(PathOf("runtime"));
            foreach (var source in Directory.EnumerateFiles(Path.Combine(VendoredContracts, "runtime")))
            {
                File.Copy(source, PathOf("runtime/" + Path.GetFileName(source)));
            }
        }

        public string PathOf(string relativePath) => Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));

        public string RewriteManifest(Func<IEnumerable<string>, IEnumerable<string>> edit) =>
            RewriteManifestText(text =>
            {
                var lines = edit(text.TrimEnd('\n').Split('\n')).OrderBy(line => line[66..], StringComparer.Ordinal);
                return string.Join('\n', lines) + "\n";
            });

        public string RewriteManifestText(Func<string, string> edit)
        {
            var manifest = PathOf("manifest.sha256");
            var bytes = Encoding.UTF8.GetBytes(edit(File.ReadAllText(manifest)));
            File.WriteAllBytes(manifest, bytes);
            return Convert.ToHexStringLower(SHA256.HashData(bytes));
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);

        private static void CopyTree(string source, string target)
        {
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var destination = Path.Combine(target, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination);
            }
        }
    }
}
