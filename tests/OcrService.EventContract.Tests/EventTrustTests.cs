using System.Buffers.Text;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OcrService.Infrastructure.Trust;

namespace OcrService.EventContract.Tests;

// G3 event-origin authenticity (Critical-review draft). Same rules and codes as
// paperless-ngx documents/ocr_event_trust.py; cross-language vectors run in the interop runner.
[SupportedOSPlatform("linux")]
public sealed class EventTrustTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);
    private const string Env = "local-disposable";
    private readonly string root = Directory.CreateTempSubdirectory("g3-trust-").FullName;
    private readonly JsonArray entries = [];
    private readonly Dictionary<string, string> privateKeys = [];

    public EventTrustTests()
    {
        AddKey("svc-1", "ocr-service", ["OcrCompleted", "OcrFailed"]);
        AddKey("acl-1", "paperless-acl", ["DocumentReceived"]);
    }

    public void Dispose() => Directory.Delete(root, true);

    private static string Stamp(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ");

    private JsonObject AddKey(string id, string principal, string[] types)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var path = Path.Combine(root, id + ".pem");
        File.WriteAllText(path, key.ExportPkcs8PrivateKeyPem());
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        privateKeys[id] = path;
        var entry = new JsonObject
        {
            ["key_id"] = id, ["principal"] = principal, ["alg"] = "ES256",
            ["public_key"] = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()), ["environment"] = Env,
            ["event_types"] = new JsonArray(types.Select(t => (JsonNode)t!).ToArray()),
            ["not_before"] = Stamp(Now.AddDays(-30)), ["not_after"] = Stamp(Now.AddDays(30)), ["compromised"] = false
        };
        entries.Add(entry);
        return entry;
    }

    private TrustKeyRegistry Registry()
    {
        var raw = Encoding.UTF8.GetBytes(new JsonObject { ["registry_version"] = 1, ["keys"] = entries.DeepClone() }.ToJsonString());
        var path = Path.Combine(root, "registry.json");
        File.WriteAllBytes(path, raw);
        return TrustKeyRegistry.Load(path, Convert.ToHexStringLower(SHA256.HashData(raw)));
    }

    private static string Event(string type, string producer) => new JsonObject
    {
        ["event_type"] = type, ["event_id"] = Guid.NewGuid().ToString(), ["request_id"] = Guid.NewGuid().ToString(),
        ["producer"] = producer, ["payload"] = new JsonObject { ["x"] = "synthetic" }
    }.ToJsonString();

    private EventSigner Signer(string keyId = "svc-1", string issuer = "ocr-service") =>
        new(privateKeys[keyId], keyId, issuer, Env);

    private static string SignOutcome(EventSigner signer, string body, string consumer = "paperless-acl", DateTimeOffset? at = null)
    {
        using var doc = JsonDocument.Parse(body);
        var e = doc.RootElement;
        return signer.Sign(body, e.GetProperty("event_type").GetString()!, e.GetProperty("event_id").GetString()!,
            e.GetProperty("request_id").GetString()!, e.GetProperty("producer").GetString()!, consumer, at ?? Now, null);
    }

    private EventVerifier Acl(string consumer = "paperless-acl", string environment = Env) => new(Registry(), environment, consumer);

    private static string Code(Action action) => Assert.Throws<TrustException>(action).Code;

    private static string Tamper(string sidecar, string key, JsonNode? value)
    {
        var node = JsonNode.Parse(sidecar)!.AsObject();
        var protectedValue = node["protected"]!.GetValue<string>();
        var header = JsonNode.Parse(Base64Url.DecodeFromChars(protectedValue))!.AsObject();
        header[key] = value;
        node["protected"] = Base64Url.EncodeToString(Encoding.ASCII.GetBytes(header.ToJsonString()));
        return node.ToJsonString();
    }

    [Fact]
    public void Outcome_round_trip_returns_verified_header()
    {
        var body = Event("OcrCompleted", "ocr-service");
        var header = Acl().Verify(body, SignOutcome(Signer(), body), Now, "ocr-service");
        Assert.Equal("ocr-service", header["issuer"]);
        Assert.False(header.ContainsKey("admission_expires_at"));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body))), header["event_sha256"]);
    }

    [Fact]
    public void Request_requires_admission_deadline_and_outcome_forbids_it()
    {
        var request = Event("DocumentReceived", "paperless-acl");
        Assert.Equal("TRUST_ADMISSION", Code(() => SignOutcome(Signer("acl-1", "paperless-acl"), request, "ocr-service")));
        var outcome = Event("OcrFailed", "ocr-service");
        using var doc = JsonDocument.Parse(outcome);
        Assert.Equal("TRUST_ADMISSION", Code(() => Signer().Sign(outcome, "OcrFailed",
            doc.RootElement.GetProperty("event_id").GetString()!, doc.RootElement.GetProperty("request_id").GetString()!,
            "ocr-service", "paperless-acl", Now, Now)));
    }

    [Fact]
    public void Missing_malformed_and_changed_bytes_are_rejected()
    {
        var body = Event("OcrCompleted", "ocr-service");
        var verifier = Acl();
        Assert.Equal("TRUST_MISSING", Code(() => verifier.Verify(body, null, Now)));
        foreach (var bad in new[] { "{", "[]", "{\"v\":1}", "{\"v\":2,\"protected\":\"a\",\"signature\":\"b\"}",
                     "{\"v\":1,\"protected\":\"!!\",\"signature\":\"AA\"}" })
            Assert.Equal("TRUST_MALFORMED", Code(() => verifier.Verify(body, bad, Now)));
        var sidecar = SignOutcome(Signer(), body);
        Assert.Equal("TRUST_DIGEST", Code(() => verifier.Verify(body + " ", sidecar, Now)));
        Assert.Equal("TRUST_SIGNATURE", Code(() => verifier.Verify(body, Tamper(sidecar, "intended_consumer", "x"), Now)));
        Assert.Equal("TRUST_ALGORITHM", Code(() => verifier.Verify(body, Tamper(sidecar, "alg", "EdDSA"), Now)));
        Assert.Equal("TRUST_MALFORMED", Code(() => verifier.Verify(body, Tamper(sidecar, "event_id", "x"), Now)));
        Assert.Equal("TRUST_MALFORMED", Code(() => verifier.Verify(body, Tamper(sidecar, "extra", "x"), Now)));
    }

    [Fact]
    public void Bindings_are_enforced()
    {
        var body = Event("OcrCompleted", "ocr-service");
        var sidecar = SignOutcome(Signer(), body);
        Assert.Equal("TRUST_ENVIRONMENT", Code(() => Acl(environment: "production").Verify(body, sidecar, Now)));
        Assert.Equal("TRUST_CONSUMER", Code(() => Acl(consumer: "search-service").Verify(body, sidecar, Now)));
        Assert.Equal("TRUST_PRINCIPAL", Code(() => Acl().Verify(body, sidecar, Now, "other-service")));
        // The service key cannot impersonate the ACL or sign request types.
        var forged = SignOutcome(Signer("svc-1", "paperless-acl"), Event("OcrCompleted", "paperless-acl"));
        Assert.Equal("TRUST_PRINCIPAL", Code(() => Acl().Verify(Event("OcrCompleted", "paperless-acl"), forged, Now)));
        var unknownKey = new EventSigner(privateKeys["svc-1"], "ghost", "ocr-service", Env);
        Assert.Equal("TRUST_KEY_UNKNOWN", Code(() => Acl().Verify(body, SignOutcome(unknownKey, body), Now)));
        using var doc = JsonDocument.Parse(body);
        var mismatched = Signer().Sign(body, "OcrCompleted", Guid.NewGuid().ToString(),
            doc.RootElement.GetProperty("request_id").GetString()!, "ocr-service", "paperless-acl", Now, null);
        Assert.Equal("TRUST_BINDING", Code(() => Acl().Verify(body, mismatched, Now)));
    }

    [Fact]
    public void Event_type_allowlist_validity_future_and_compromise()
    {
        var typed = SignOutcome(Signer("acl-1", "paperless-acl"), Event("OcrCompleted", "paperless-acl"));
        Assert.Equal("TRUST_EVENT_TYPE", Code(() => Acl().Verify(Event("OcrCompleted", "paperless-acl"), typed, Now)));

        AddKey("old", "ocr-service", ["OcrCompleted"])["not_after"] = Stamp(Now.AddDays(-1));
        AddKey("bad", "ocr-service", ["OcrCompleted"])["compromised"] = true;
        var verifier = Acl();
        var body = Event("OcrCompleted", "ocr-service");
        Assert.Equal("old", verifier.Verify(body, SignOutcome(Signer("old"), body, at: Now.AddDays(-2)), Now)["key_id"]);
        Assert.Equal("TRUST_KEY_VALIDITY", Code(() => verifier.Verify(body, SignOutcome(Signer("old"), body), Now)));
        Assert.Equal("TRUST_KEY_REVOKED", Code(() => verifier.Verify(body, SignOutcome(Signer("bad"), body, at: Now.AddDays(-2)), Now)));
        Assert.Equal("TRUST_FUTURE", Code(() => verifier.Verify(body, SignOutcome(Signer(), body, at: Now.AddSeconds(61)), Now)));
        Assert.NotNull(verifier.Verify(body, SignOutcome(Signer(), body, at: Now.AddSeconds(60)), Now));
    }

    [Fact]
    public void Registry_is_pinned_and_validated()
    {
        Registry();
        var path = Path.Combine(root, "registry.json");
        Assert.Equal("TRUST_REGISTRY_DIGEST", Code(() => TrustKeyRegistry.Load(path, new string('0', 64))));
        foreach (var (key, value) in new (string, JsonNode?)[]
                 {
                     ("alg", "EdDSA"), ("event_types", new JsonArray("Unknown")), ("principal", "bad principal"),
                     ("compromised", "no"), ("public_key", Convert.ToBase64String("not a key"u8.ToArray())),
                     ("not_before", "2027-01-01T00:00:00Z"), ("unexpected", 1)
                 })
        {
            var original = entries[0]!.DeepClone();
            entries[0]![key] = value;
            Assert.Equal("TRUST_REGISTRY", Code(() => Registry()));
            entries[0] = original;
        }
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        entries[0]!["public_key"] = Convert.ToBase64String(p384.ExportSubjectPublicKeyInfo());
        Assert.Equal("TRUST_REGISTRY", Code(() => Registry()));
    }

    [Fact]
    public void Signing_key_must_be_owner_only_p256_and_paths_are_not_disclosed()
    {
        File.SetUnixFileMode(privateKeys["svc-1"], UnixFileMode.UserRead | UnixFileMode.GroupRead);
        Assert.Equal("TRUST_SIGNING_KEY", Code(() => Signer()));
        var missing = Path.Combine(root, "missing.pem");
        var error = Assert.Throws<TrustException>(() => new EventSigner(missing, "k", "ocr-service", Env));
        Assert.DoesNotContain(missing, error.Message);
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var path = Path.Combine(root, "p384.pem");
        File.WriteAllText(path, p384.ExportPkcs8PrivateKeyPem());
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Assert.Equal("TRUST_SIGNING_KEY", Code(() => new EventSigner(path, "k", "ocr-service", Env)));
        Assert.Equal("TRUST_HEADER", Code(() => SignOutcome(Signer("acl-1", "paperless-acl"), Event("OcrCompleted", "paperless-acl"), "bad consumer\n")));
    }

    [Fact]
    public void Duplicate_json_keys_are_rejected()
    {
        var body = Event("OcrCompleted", "ocr-service");
        var node = JsonNode.Parse(SignOutcome(Signer(), body))!.AsObject();
        var header = Encoding.ASCII.GetString(Base64Url.DecodeFromChars(node["protected"]!.GetValue<string>()));
        node["protected"] = Base64Url.EncodeToString(Encoding.ASCII.GetBytes(header[..^1] + ",\"intended_consumer\":\"other\"}"));
        Assert.Equal("TRUST_MALFORMED", Code(() => Acl().Verify(body, node.ToJsonString(), Now)));
        var path = Path.Combine(root, "dup.json");
        var raw = "{\"registry_version\":1,\"keys\":[],\"keys\":[]}"u8.ToArray();
        File.WriteAllBytes(path, raw);
        Assert.Equal("TRUST_REGISTRY", Code(() => TrustKeyRegistry.Load(path, Convert.ToHexStringLower(SHA256.HashData(raw)))));
    }
}
