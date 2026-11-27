using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OcrService.Infrastructure.Trust;

// G3 event-origin authenticity — Critical-review DRAFT (owner-requested, 2026-11-05).
// Mirrors paperless-ngx documents/ocr_event_trust.py: detached sidecar
// {"v":1,"protected":b64url(header),"signature":b64url(P1363 r||s)} beside unmodified G5 v2 event
// bytes; ES256 pinned per key (the .NET base library has no Ed25519, which G3 prefers); pinned
// registry with principal, environment, event-type allowlist, validity and compromise flag.
// Wired (default-off, Trust:Enabled) into ValkeyEventStreams (signing) and OcrRequestWorker (verification).

/// <summary>G3 principals: the registry principal must equal the event <c>producer</c>.</summary>
public static class TrustParties
{
    /// <summary>Canonical request-producing and outcome-consuming ACL principal.</summary>
    public const string Acl = "paperless-acl";
    /// <summary>Canonical request-consuming and outcome-producing OCR service principal.</summary>
    public const string Service = "ocr-service";
}

/// <summary>Stable safe failure code; never carries key material, paths or event content.</summary>
/// <param name="code">Stable non-sensitive trust failure code.</param>
public sealed class TrustException(string code) : Exception(code)
{
    /// <summary>Stable non-sensitive event-trust rejection code.</summary>
    public string Code { get; } = code;
}

/// <summary>Closed detached-signature syntax shared with the retained Python verifier.</summary>
internal static partial class TrustFormat
{
    /// <summary>Required ES256 algorithm identifier; messages cannot select another algorithm.</summary>
    public const string Algorithm = "ES256";
    /// <summary>Event type requiring a signed first-admission expiry.</summary>
    public const string RequestType = "DocumentReceived";
    /// <summary>Allowed future signing-clock skew; not a message-ordering guarantee.</summary>
    public static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(60); // G3 proposal; never ordering
    /// <summary>Closed request/success/failure event type set allowed by this verifier.</summary>
    public static readonly HashSet<string> EventTypes = ["DocumentReceived", "OcrCompleted", "OcrFailed"];
    /// <summary>Exact common protected-header fields; requests additionally require admission expiry.</summary>
    public static readonly HashSet<string> HeaderKeys =
    [
        "alg", "key_id", "issuer", "environment", "intended_consumer", "event_type", "event_id", "request_id",
        "producer", "signed_at", "event_sha256"
    ];
    /// <summary>Required signing-key curve object identifier.</summary>
    private const string P256 = "1.2.840.10045.3.1.7";

    /// <summary>Pattern for bounded trust principal and key identities.</summary>
    /// <returns>The compiled expression for the documented closed syntax.</returns>
    [GeneratedRegex("\\A[A-Za-z0-9][A-Za-z0-9._:-]{0,127}\\z", RegexOptions.CultureInvariant)]
    public static partial Regex Name();
    /// <summary>Pattern for canonical lowercase event/request GUIDs.</summary>
    /// <returns>The compiled expression for the documented closed syntax.</returns>
    [GeneratedRegex("\\A[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\\z", RegexOptions.CultureInvariant)]
    public static partial Regex Uuid();
    /// <summary>Pattern for canonical lowercase SHA-256 identities.</summary>
    /// <returns>The compiled expression for the documented closed syntax.</returns>
    [GeneratedRegex("\\A[0-9a-f]{64}\\z", RegexOptions.CultureInvariant)]
    public static partial Regex Digest();
    /// <summary>Pattern for whole-second UTC trust timestamps.</summary>
    /// <returns>The compiled expression for the documented closed syntax.</returns>
    [GeneratedRegex("\\A\\d{4}-\\d{2}-\\d{2}T\\d{2}:\\d{2}:\\d{2}Z\\z", RegexOptions.CultureInvariant)]
    public static partial Regex Stamp();
    /// <summary>Pattern for unpadded base64url sidecar values.</summary>
    /// <returns>The compiled expression for the documented closed syntax.</returns>
    [GeneratedRegex("\\A[A-Za-z0-9_-]+\\z", RegexOptions.CultureInvariant)]
    public static partial Regex B64Url();

    /// <summary>Formats trust timestamps as whole-second UTC values.</summary>
    /// <param name="value">Timestamp rendered in the exact whole-second UTC trust format.</param>
    /// <returns>The exact whole-second UTC trust timestamp.</returns>
    public static string Format(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    /// <summary>Parses the exact trust timestamp format or raises the supplied safe code.</summary>
    /// <param name="value">Optional encoded timestamp that must match the exact trust format.</param>
    /// <param name="code">Stable non-sensitive trust failure code.</param>
    /// <returns>The bounded scheduling or parsed UTC timestamp.</returns>
    public static DateTimeOffset Parse(string? value, string code)
    {
        if (value is null || !Stamp().IsMatch(value) || !DateTimeOffset.TryParseExact(value, "yyyy-MM-ddTHH:mm:ssZ",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            throw new TrustException(code);
        return parsed;
    }

    /// <summary>Validates a header value with the field-specific closed syntax.</summary>
    /// <param name="name">Protected-header field selecting its closed validation syntax.</param>
    /// <param name="value">String value to check against the selected protected-header syntax.</param>
    public static void HeaderValue(string name, string? value)
    {
        var pattern = name switch
        {
            "event_id" or "request_id" => Uuid(), "event_sha256" => Digest(),
            "signed_at" or "admission_expires_at" => Stamp(), _ => Name()
        };
        if (value is null || !pattern.IsMatch(value) || (name == "event_type" && !EventTypes.Contains(value)))
            throw new TrustException("TRUST_HEADER");
    }

    /// <summary>Decodes only permitted base64url content and maps malformed data to safe rejection.</summary>
    /// <param name="value">Unpadded base64url-encoded sidecar field.</param>
    /// <returns>The decoded base64url sidecar field bytes; malformed input raises TRUST_MALFORMED.</returns>
    public static byte[] Decode(string? value)
    {
        if (value is null || !B64Url().IsMatch(value)) throw new TrustException("TRUST_MALFORMED");
        try { return Base64Url.DecodeFromChars(value); }
        catch (FormatException) { throw new TrustException("TRUST_MALFORMED"); }
    }

    /// <summary>String-valued object with no duplicate keys (both languages reject duplicates).</summary>
    /// <param name="json">Bounded external or helper JSON to validate.</param>
    /// <param name="code">Stable non-sensitive trust failure code.</param>
    /// <returns>The ordinal string-valued JSON object with duplicate property names rejected.</returns>
    public static Dictionary<string, string> StringObject(ReadOnlySpan<byte> json, string code)
    {
        try
        {
            using var document = JsonDocument.Parse(json.ToArray());
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new TrustException(code);
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
                if (property.Value.ValueKind != JsonValueKind.String || !result.TryAdd(property.Name, property.Value.GetString()!))
                    throw new TrustException(code);
            return result;
        }
        catch (JsonException) { throw new TrustException(code); }
    }

    /// <summary>Checks the public curve identity without exporting private key material.</summary>
    /// <param name="key">Public elliptic-curve key whose curve is inspected; no private key is required.</param>
    /// <returns>True only when the public key uses the required P-256 curve.</returns>
    public static bool IsP256(ECDsa key) => key.ExportParameters(false).Curve.Oid?.Value == P256;
}

/// <summary>Locally approved public verification key with principal, environment, validity and event-type constraints.</summary>
/// <param name="KeyId">Locally approved public key identifier.</param>
/// <param name="Principal">Approved event-producing principal.</param>
/// <param name="Environment">Approved trust environment.</param>
/// <param name="EventTypes">Event types the key may sign.</param>
/// <param name="NotBefore">Inclusive earliest valid signing timestamp.</param>
/// <param name="NotAfter">Inclusive latest valid signing timestamp.</param>
/// <param name="Compromised">Whether the registry revokes this key.</param>
/// <param name="PublicKey">Imported public P-256 verification key.</param>
public sealed record TrustKey(string KeyId, string Principal, string Environment, IReadOnlySet<string> EventTypes,
    DateTimeOffset NotBefore, DateTimeOffset NotAfter, bool Compromised, ECDsa PublicKey);

/// <summary>Locally pinned, operator-approved verification registry; keys are never fetched from messages.</summary>
public sealed class TrustKeyRegistry
{
    /// <summary>Exact accepted verification-key entry fields.</summary>
    private static readonly HashSet<string> Fields =
        ["key_id", "principal", "alg", "public_key", "environment", "event_types", "not_before", "not_after", "compromised"];
    /// <summary>Verified unique keys indexed by the locally approved key identifier.</summary>
    private readonly Dictionary<string, TrustKey> keys;

    /// <summary>Retains the already validated local verification-key map.</summary>
    /// <param name="keys">Validated unique public verification keys.</param>
    private TrustKeyRegistry(Dictionary<string, TrustKey> keys) => this.keys = keys;

    /// <summary>Verifies registry bytes against the configured digest and rejects malformed or duplicate key entries.</summary>
    /// <param name="path">Private file path read or measured by this operation.</param>
    /// <param name="expectedSha256">Expected lowercase SHA-256 identity of the local trust registry.</param>
    /// <returns>The validated digest-pinned public verification-key registry.</returns>
    public static TrustKeyRegistry Load(string path, string expectedSha256)
    {
        var raw = File.ReadAllBytes(path);
        if (Convert.ToHexStringLower(SHA256.HashData(raw)) != expectedSha256) throw new TrustException("TRUST_REGISTRY_DIGEST");
        try
        {
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Names(root) is not { Count: 2 } top ||
                !top.SetEquals(["registry_version", "keys"]) || root.GetProperty("registry_version").ValueKind != JsonValueKind.Number ||
                root.GetProperty("registry_version").GetInt32() != 1 || root.GetProperty("keys").ValueKind != JsonValueKind.Array)
                throw new TrustException("TRUST_REGISTRY");
            var result = new Dictionary<string, TrustKey>(StringComparer.Ordinal);
            foreach (var entry in root.GetProperty("keys").EnumerateArray())
            {
                var key = Entry(entry);
                if (!result.TryAdd(key.KeyId, key)) throw new TrustException("TRUST_REGISTRY");
            }
            return new TrustKeyRegistry(result);
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException or
                                          CryptographicException or KeyNotFoundException)
        { throw new TrustException("TRUST_REGISTRY"); }
    }

    /// <summary>Collects object field names while rejecting duplicates.</summary>
    /// <param name="value">Registry event-type allowlist array whose bounded unique names are checked.</param>
    /// <returns>Unique JSON property names, or null when duplicate names are present.</returns>
    private static HashSet<string>? Names(JsonElement value)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!names.Add(property.Name)) return null;
        return names;
    }

    /// <summary>Validates one closed registry entry and imports its public P-256 key.</summary>
    /// <param name="entry">One locally approved registry key entry.</param>
    /// <returns>The locally approved public verification key and its constraints.</returns>
    private static TrustKey Entry(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object || Names(entry) is not { } names || !names.SetEquals(Fields))
            throw new TrustException("TRUST_REGISTRY");
        // Requires a string-valued key registry property without coercion.
        string Text(string name) => entry.GetProperty(name).ValueKind == JsonValueKind.String
            ? entry.GetProperty(name).GetString()! : throw new TrustException("TRUST_REGISTRY");
        if (Text("alg") != TrustFormat.Algorithm) throw new TrustException("TRUST_REGISTRY");
        string[] identity = [Text("key_id"), Text("principal"), Text("environment")];
        var types = entry.GetProperty("event_types");
        var compromised = entry.GetProperty("compromised");
        if (identity.Any(v => !TrustFormat.Name().IsMatch(v)) || types.ValueKind != JsonValueKind.Array ||
            types.GetArrayLength() == 0 || types.EnumerateArray().Any(t => t.ValueKind != JsonValueKind.String ||
                !TrustFormat.EventTypes.Contains(t.GetString()!)) ||
            compromised.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new TrustException("TRUST_REGISTRY");
        var notBefore = TrustFormat.Parse(Text("not_before"), "TRUST_REGISTRY");
        var notAfter = TrustFormat.Parse(Text("not_after"), "TRUST_REGISTRY");
        if (notBefore >= notAfter) throw new TrustException("TRUST_REGISTRY");
        var publicKey = ECDsa.Create();
        var spki = Convert.FromBase64String(Text("public_key"));
        publicKey.ImportSubjectPublicKeyInfo(spki, out var read);
        if (read != spki.Length || !TrustFormat.IsP256(publicKey)) throw new TrustException("TRUST_REGISTRY");
        return new TrustKey(identity[0], identity[1], identity[2],
            types.EnumerateArray().Select(t => t.GetString()!).ToHashSet(StringComparer.Ordinal),
            notBefore, notAfter, compromised.GetBoolean(), publicKey);
    }

    /// <summary>Returns the locally registered key or rejects an unknown key identifier.</summary>
    /// <param name="keyId">Non-secret key identifier in the local trust registry.</param>
    /// <returns>The locally approved public verification key and its constraints.</returns>
    public TrustKey Get(string keyId) =>
        keys.TryGetValue(keyId, out var key) ? key : throw new TrustException("TRUST_KEY_UNKNOWN");
}

/// <summary>Creates a detached ES256 sidecar bound to the exact event bytes and intended consumer.</summary>
public sealed class EventSigner
{
    /// <summary>Private P-256 signing object loaded only from the restricted local key file.</summary>
    private readonly ECDsa key;
    /// <summary>Non-secret signing key identifier recorded in the protected header.</summary>
    public string KeyId { get; }
    /// <summary>Principal that must also identify the event producer.</summary>
    public string Issuer { get; }
    /// <summary>Trust environment bound into every protected header.</summary>
    public string Environment { get; }

    /// <summary>Loads a restricted Linux P-256 signing key and validates the non-secret trust identities.</summary>
    /// <param name="privateKeyPath">Restricted local private-key file path; never key content.</param>
    /// <param name="keyId">Non-secret key identifier in the local trust registry.</param>
    /// <param name="issuer">Principal producing the signed event.</param>
    /// <param name="environment">Expected trust environment.</param>
    public EventSigner(string privateKeyPath, string keyId, string issuer, string environment)
    {
        foreach (var value in new[] { keyId, issuer, environment }) TrustFormat.HeaderValue("key_id", value);
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        key = ECDsa.Create();
        try
        {
            var group = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
            if (!File.Exists(privateKeyPath) || (File.GetUnixFileMode(privateKeyPath) & group) != 0)
                throw new TrustException("TRUST_SIGNING_KEY");
            key.ImportFromPem(File.ReadAllText(privateKeyPath));
            if (!TrustFormat.IsP256(key)) throw new TrustException("TRUST_SIGNING_KEY");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
                                          CryptographicException)
        { throw new TrustException("TRUST_SIGNING_KEY"); }
        (KeyId, Issuer, Environment) = (keyId, issuer, environment);
    }

    /// <summary>Returns only key identifier and issuer, excluding private key content.</summary>
    /// <returns>Non-secret signer identity only.</returns>
    public override string ToString() => $"EventSigner({KeyId}, {Issuer})";

    /// <summary>Binds exact UTF-8 event bytes, identity, consumer and request admission expiry into a detached signature.</summary>
    /// <param name="body">Serialized event envelope to validate or retain.</param>
    /// <param name="eventType">Closed request or terminal event type.</param>
    /// <param name="eventId">Stable event identity used for confirmation or quarantine.</param>
    /// <param name="requestId">Stable request identifier retained across delivery and recovery.</param>
    /// <param name="producer">Principal declared by the unchanged event envelope.</param>
    /// <param name="intendedConsumer">Principal to which the detached event is addressed.</param>
    /// <param name="signedAt">Signing time bound into the protected header.</param>
    /// <param name="admissionExpiresAt">Required first-admission expiry for requests; absent for terminal outcomes.</param>
    /// <returns>A detached ES256 trust sidecar; the envelope bytes remain unchanged.</returns>
    public string Sign(string body, string eventType, string eventId, string requestId, string producer,
        string intendedConsumer, DateTimeOffset signedAt, DateTimeOffset? admissionExpiresAt)
    {
        var header = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["alg"] = TrustFormat.Algorithm, ["key_id"] = KeyId, ["issuer"] = Issuer, ["environment"] = Environment,
            ["intended_consumer"] = intendedConsumer, ["event_type"] = eventType, ["event_id"] = eventId,
            ["request_id"] = requestId, ["producer"] = producer, ["signed_at"] = TrustFormat.Format(signedAt),
            ["event_sha256"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)))
        };
        if ((eventType == TrustFormat.RequestType) != admissionExpiresAt.HasValue) throw new TrustException("TRUST_ADMISSION");
        if (admissionExpiresAt is { } deadline) header["admission_expires_at"] = TrustFormat.Format(deadline);
        foreach (var (name, value) in header) TrustFormat.HeaderValue(name, value);
        var protectedValue = Base64Url.EncodeToString(Encoding.ASCII.GetBytes(JsonSerializer.Serialize(header)));
        var signature = key.SignData(Encoding.ASCII.GetBytes(protectedValue), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return JsonSerializer.Serialize(new SortedDictionary<string, object>(StringComparer.Ordinal)
            { ["protected"] = protectedValue, ["signature"] = Base64Url.EncodeToString(signature), ["v"] = 1 });
    }
}

/// <summary>Verifies detached event origin against the locally pinned registry and exact envelope identity.</summary>
/// <remarks>Signature validity does not prove document authorization or canonical application. First-admission expiry is enforced by the worker after verification; duplicate admitted work can still recover under its original identity.</remarks>
/// <param name="registry">Locally pinned and validated public event-verification registry.</param>
/// <param name="environment">Expected trust environment.</param>
/// <param name="consumer">Expected intended event consumer.</param>
public sealed class EventVerifier(TrustKeyRegistry registry, string environment, string consumer)
{
    /// <summary>Returns the verified protected header. Same check order and codes as the Python verifier.</summary>
    /// <param name="body">Serialized event envelope to validate or retain.</param>
    /// <param name="sidecar">Detached signature beside the unchanged event bytes.</param>
    /// <param name="now">Current clock observation for future-signature checks.</param>
    /// <param name="expectedPrincipal">Optional required registry principal in addition to producer/issuer binding.</param>
    /// <returns>The verified protected header bound to the exact event and expected trust identities.</returns>
    public IReadOnlyDictionary<string, string> Verify(string body, string? sidecar, DateTimeOffset now,
        string? expectedPrincipal = null)
    {
        if (sidecar is null) throw new TrustException("TRUST_MISSING");
        var (header, protectedBytes, signature) = Parse(sidecar);
        var key = registry.Get(header["key_id"]);
        if (header["alg"] != TrustFormat.Algorithm) throw new TrustException("TRUST_ALGORITHM");
        if (!key.PublicKey.VerifyData(protectedBytes, signature, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new TrustException("TRUST_SIGNATURE");
        if (key.Compromised) throw new TrustException("TRUST_KEY_REVOKED");
        if (header["environment"] != key.Environment || key.Environment != environment) throw new TrustException("TRUST_ENVIRONMENT");
        if (header["intended_consumer"] != consumer) throw new TrustException("TRUST_CONSUMER");
        if (header["issuer"] != key.Principal || (expectedPrincipal is not null && header["issuer"] != expectedPrincipal))
            throw new TrustException("TRUST_PRINCIPAL");
        if (!key.EventTypes.Contains(header["event_type"])) throw new TrustException("TRUST_EVENT_TYPE");
        var signedAt = TrustFormat.Parse(header["signed_at"], "TRUST_MALFORMED");
        if (signedAt < key.NotBefore || signedAt > key.NotAfter) throw new TrustException("TRUST_KEY_VALIDITY");
        if (signedAt > now + TrustFormat.ClockSkew) throw new TrustException("TRUST_FUTURE");
        if (header["event_sha256"] != Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body))))
            throw new TrustException("TRUST_DIGEST");
        try
        {
            using var document = JsonDocument.Parse(body);
            var e = document.RootElement;
            foreach (var name in new[] { "event_type", "event_id", "request_id", "producer" })
                if (e.GetProperty(name).GetString() != header[name]) throw new TrustException("TRUST_BINDING");
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException)
        { throw new TrustException("TRUST_BINDING"); }
        if (header["producer"] != header["issuer"]) throw new TrustException("TRUST_BINDING");
        return header;
    }

    /// <summary>Requires a closed sidecar/header shape and a 64-byte P1363 signature before cryptographic verification.</summary>
    /// <param name="sidecar">Detached signature beside the unchanged event bytes.</param>
    /// <returns>The parsed protected header, exact signed ASCII bytes and fixed-format signature.</returns>
    private static (Dictionary<string, string>, byte[], byte[]) Parse(string sidecar)
    {
        string protectedValue, signatureValue;
        try
        {
            using var document = JsonDocument.Parse(sidecar);
            var root = document.RootElement;
            var names = root.ValueKind == JsonValueKind.Object ? root.EnumerateObject().Select(p => p.Name).ToList() : null;
            if (names is null || names.Count != 3 || !names.ToHashSet().SetEquals(["v", "protected", "signature"]) ||
                root.GetProperty("v").ValueKind != JsonValueKind.Number || root.GetProperty("v").GetRawText() != "1" ||
                root.GetProperty("protected").ValueKind != JsonValueKind.String ||
                root.GetProperty("signature").ValueKind != JsonValueKind.String)
                throw new TrustException("TRUST_MALFORMED");
            protectedValue = root.GetProperty("protected").GetString()!;
            signatureValue = root.GetProperty("signature").GetString()!;
        }
        catch (JsonException) { throw new TrustException("TRUST_MALFORMED"); }
        var header = TrustFormat.StringObject(TrustFormat.Decode(protectedValue), "TRUST_MALFORMED");
        var signature = TrustFormat.Decode(signatureValue);
        if (signature.Length != 64) throw new TrustException("TRUST_MALFORMED");
        var expected = new HashSet<string>(TrustFormat.HeaderKeys, StringComparer.Ordinal);
        if (header.GetValueOrDefault("event_type") == TrustFormat.RequestType) expected.Add("admission_expires_at");
        if (!expected.SetEquals(header.Keys)) throw new TrustException("TRUST_MALFORMED");
        try { foreach (var (name, value) in header) TrustFormat.HeaderValue(name, value); }
        catch (TrustException) { throw new TrustException("TRUST_MALFORMED"); }
        return (header, Encoding.ASCII.GetBytes(protectedValue), signature);
    }
}
