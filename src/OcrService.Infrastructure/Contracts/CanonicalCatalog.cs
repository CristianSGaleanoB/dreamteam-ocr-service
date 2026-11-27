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
/// <see cref="InvalidDataException"/>. Current host/provider composition invokes this check
/// before loading schemas. Distribution integrity does not grant processing or document authority.
/// </summary>
/// <remarks>Verifies the digest-pinned catalog and runtime validator distribution before callers load schemas. Current API/provider composition calls this verification during startup; the returned catalog is integration validation, not authorization to process or apply documents.</remarks>
public static partial class CanonicalCatalog
{
    /// <summary>SHA-256 of <c>contracts/manifest.sha256</c>. Change it only when re-vendoring
    /// from the canonical source (see <c>contracts/README.md</c>).</summary>
    public const string PinnedManifestSha256 = "374a2048e143ed6e6aaf6a2c80d37706739eb425e973fe238f9992844f0bf8d2";

    /// <summary>Digest distribution filename verified before loading any schemas.</summary>
    private const string ManifestName = "manifest.sha256";
    /// <summary>Distribution subtree containing canonical schemas, profiles and vectors.</summary>
    private const string CatalogScope = "catalog";
    /// <summary>Distribution subtree containing the pinned contract-validator sources.</summary>
    private const string RuntimeScope = "runtime";

    /// <summary>Verifies the distribution under <paramref name="contractsRoot"/> and returns the
    /// verified catalog directory.</summary>
    /// <param name="contractsRoot">Root of the digest-pinned contract distribution.</param>
    /// <param name="expectedManifestSha256">Expected lowercase SHA-256 identity of the distribution manifest.</param>
    /// <returns>The absolute verified catalog directory; integrity failure throws instead of returning a path.</returns>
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
    /// <param name="contractsRoot">Root of the digest-pinned contract distribution.</param>
    /// <param name="expectedManifestSha256">Expected lowercase SHA-256 identity of the distribution manifest.</param>
    /// <returns>The canonical event validator loaded only after distribution verification.</returns>
    public static EventContracts LoadEventContracts(string contractsRoot, string expectedManifestSha256 = PinnedManifestSha256) =>
        new(Verify(contractsRoot, expectedManifestSha256));

    // Canonical manifest form, produced by the re-vendor procedure: "<sha256>  <path>\n" lines in
    // ordinal path order, LF only. Rejecting other forms keeps one manifest byte sequence per content,
    // which is what makes the pinned manifest digest meaningful.
    /// <summary>Requires canonical sorted LF-only digest entries in the allowed catalog/runtime scopes.</summary>
    /// <param name="manifest">Exact UTF-8 bytes of the pinned distribution manifest.</param>
    /// <returns>The ordinal relative-path to SHA-256 map from the canonical manifest.</returns>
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
    /// <summary>Enumerates ordinary distributed assets so unlisted or missing files fail verification.</summary>
    /// <param name="root">Absolute verified distribution root.</param>
    /// <returns>Relative distributed paths used to reject unlisted catalog/runtime files.</returns>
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
    /// <summary>Rejects duplicate JSON schema identifiers across the verified catalog.</summary>
    /// <param name="catalog">Verified catalog directory containing schemas, profiles and vectors.</param>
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

    /// <summary>Reads the supported schema identifier from a catalog JSON asset.</summary>
    /// <param name="path">Private file path read or measured by this operation.</param>
    /// <returns>The catalog schema identifier, or the implemented absent-identifier representation.</returns>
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

    /// <summary>Reads a distribution file while rejecting path/link violations.</summary>
    /// <param name="root">Absolute verified distribution root.</param>
    /// <param name="relativePath">Allowed catalog/runtime relative path beneath the verified distribution root.</param>
    /// <returns>The exact bounded artifact, rendition or checkpoint bytes produced or verified by this boundary.</returns>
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

    /// <summary>Computes a lowercase SHA-256 identity from distributed bytes.</summary>
    /// <param name="bytes">File or artifact content whose digest is checked.</param>
    /// <returns>The lowercase SHA-256 identity of exact supplied bytes.</returns>
    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>Creates a bounded distribution-integrity error with optional local diagnostic context.</summary>
    /// <param name="reason">Safe rejection code without event content.</param>
    /// <param name="inner">Underlying local integrity failure retained as diagnostic context.</param>
    /// <returns>A distribution-integrity failure with local diagnostic context.</returns>
    private static InvalidDataException Failure(string reason, Exception? inner = null) =>
        new($"Contract catalog integrity check failed: {reason}.", inner);

    /// <summary>Pattern requiring the canonical lowercase SHA-256 representation.</summary>
    /// <returns>The compiled expression for the documented closed syntax.</returns>
    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Sha256Hex();

    /// <summary>Pattern requiring one digest and an allowed relative distribution path.</summary>
    /// <returns>The compiled expression for the documented closed syntax.</returns>
    [GeneratedRegex("^(?<digest>[0-9a-f]{64})  (?<path>(?:catalog|runtime)(?:/[A-Za-z0-9._-]+)+)$")]
    private static partial Regex ManifestLine();
}
