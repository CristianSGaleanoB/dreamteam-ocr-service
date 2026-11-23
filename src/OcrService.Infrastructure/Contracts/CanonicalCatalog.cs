using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PaperlessAcl.Contracts;

namespace OcrService.Infrastructure.Contracts;

/// <summary>
/// Verifies the vendored, digest-pinned canonical contract distribution (decision A5) before any
/// schema is loaded. The distribution unit is <c>contracts/</c>: <c>manifest.sha256</c>, the
/// byte-identical canonical <c>catalog/</c> and the validator sources under <c>runtime/</c>.
/// Any missing, modified, unlisted or conflicting definition fails closed with
/// <see cref="InvalidDataException"/>. This is loader-level enforcement only: no host loads the
/// catalog at startup yet (Q-A5).
/// </summary>
public static partial class CanonicalCatalog
{
    /// <summary>SHA-256 of <c>contracts/manifest.sha256</c>. Change it only when re-vendoring
    /// from the canonical source (see <c>contracts/README.md</c>).</summary>
    public const string PinnedManifestSha256 = "c3895148dec53833a667e775e2c50708149539f38086c587182ca9bce0fa8a67";

    private const string ManifestName = "manifest.sha256";
    private const string CatalogScope = "catalog";
    private const string RuntimeScope = "runtime";

    /// <summary>Verifies the distribution under <paramref name="contractsRoot"/> and returns the
    /// verified catalog directory.</summary>
    public static string Verify(string contractsRoot, string expectedManifestSha256 = PinnedManifestSha256)
    {
        ArgumentNullException.ThrowIfNull(contractsRoot);
        ArgumentNullException.ThrowIfNull(expectedManifestSha256);
        if (!Sha256Hex().IsMatch(expectedManifestSha256))
        {
            throw Failure("the expected manifest digest is not a lowercase SHA-256 value");
        }

        var root = Path.GetFullPath(contractsRoot);
        var manifest = ReadDistributedFile(root, ManifestName);
        if (Digest(manifest) != expectedManifestSha256)
        {
            throw Failure($"{ManifestName} does not match the pinned manifest digest");
        }

        var entries = ParseManifest(manifest);
        foreach (var (path, digest) in entries)
        {
            if (Digest(ReadDistributedFile(root, path)) != digest)
            {
                throw Failure($"{path} does not match its manifest digest");
            }
        }

        var unlisted = DistributedFiles(root).Where(path => !entries.ContainsKey(path)).Order(StringComparer.Ordinal).ToList();
        if (unlisted.Count > 0)
        {
            throw Failure($"files not listed in {ManifestName}: {string.Join(", ", unlisted)}");
        }

        var catalog = Path.Combine(root, CatalogScope);
        if (!Directory.Exists(catalog))
        {
            throw Failure($"the {CatalogScope}/ directory is missing");
        }

        RejectDuplicateSchemaIdentifiers(catalog);
        return catalog;
    }

    /// <summary>Verifies the distribution, then loads the canonical event schemas from it.</summary>
    public static EventContracts LoadEventContracts(string contractsRoot, string expectedManifestSha256 = PinnedManifestSha256) =>
        new(Verify(contractsRoot, expectedManifestSha256));

    // Canonical manifest form, produced by the re-vendor procedure: "<sha256>  <path>\n" lines in
    // ordinal path order, LF only. Rejecting other forms keeps one manifest byte sequence per content,
    // which is what makes the pinned manifest digest meaningful.
    private static Dictionary<string, string> ParseManifest(byte[] manifest)
    {
        string text;
        try
        {
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(manifest);
        }
        catch (DecoderFallbackException exception)
        {
            throw Failure($"{ManifestName} is not valid UTF-8", exception);
        }

        if (text.Length == 0 || !text.EndsWith('\n') || text.Contains('\r'))
        {
            throw Failure($"{ManifestName} must be non-empty LF-terminated lines");
        }

        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        string? previous = null;
        foreach (var line in text[..^1].Split('\n'))
        {
            var match = ManifestLine().Match(line);
            if (!match.Success || match.Groups["path"].Value.Split('/').Any(segment => segment is "." or ".."))
            {
                throw Failure($"malformed {ManifestName} entry: '{line}'");
            }

            var path = match.Groups["path"].Value;
            if (previous is not null && string.CompareOrdinal(previous, path) >= 0)
            {
                throw Failure($"{ManifestName} entries are duplicated or not in ordinal order at '{path}'");
            }

            entries.Add(path, match.Groups["digest"].Value);
            previous = path;
        }

        return entries;
    }

    // Every file that belongs to the distribution: the whole catalog, plus the validator project and
    // sources (its bin/ and obj/ build output is not part of the distribution).
    private static IEnumerable<string> DistributedFiles(string root)
    {
        var catalog = Path.Combine(root, CatalogScope);
        var runtime = Path.Combine(root, RuntimeScope);
        var catalogFiles = Directory.Exists(catalog)
            ? Directory.EnumerateFiles(catalog, "*", SearchOption.AllDirectories)
            : [];
        var runtimeFiles = Directory.Exists(runtime)
            ? Directory.EnumerateFiles(runtime, "*", SearchOption.AllDirectories)
                .Where(path => Path.GetExtension(path) is ".cs" or ".csproj")
            : [];

        return catalogFiles.Concat(runtimeFiles)
            .Select(path => Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(path => !path.StartsWith(RuntimeScope + "/", StringComparison.Ordinal) ||
                           !path.Split('/').Any(segment => segment is "bin" or "obj"));
    }

    // EventContracts keys schemas by $id; two files declaring one $id would make the loaded
    // definition depend on enumeration order, so any repeated identifier is rejected.
    private static void RejectDuplicateSchemaIdentifiers(string catalog)
    {
        var duplicates = Directory.EnumerateFiles(catalog, "*.schema.json")
            .Select(path => (Id: SchemaIdentifier(path), File: Path.GetFileName(path)))
            .GroupBy(schema => schema.Id, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => $"{group.Key} ({string.Join(", ", group.Select(schema => schema.File).Order(StringComparer.Ordinal))})")
            .ToList();
        if (duplicates.Count > 0)
        {
            throw Failure($"conflicting definitions for schema identifier {string.Join("; ", duplicates)}");
        }
    }

    private static string SchemaIdentifier(string path)
    {
        try
        {
            using var schema = JsonDocument.Parse(File.ReadAllBytes(path));
            return schema.RootElement.GetProperty("$id").GetString()
                ?? throw Failure($"{Path.GetFileName(path)} has a null $id");
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw Failure($"{Path.GetFileName(path)} has no readable string $id", exception);
        }
    }

    private static byte[] ReadDistributedFile(string root, string relativePath)
    {
        try
        {
            return File.ReadAllBytes(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw Failure($"{relativePath} is missing or unreadable", exception);
        }
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static InvalidDataException Failure(string reason, Exception? inner = null) =>
        new($"Contract catalog integrity check failed: {reason}.", inner);

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Sha256Hex();

    [GeneratedRegex("^(?<digest>[0-9a-f]{64})  (?<path>(?:catalog|runtime)(?:/[A-Za-z0-9._-]+)+)$")]
    private static partial Regex ManifestLine();
}
