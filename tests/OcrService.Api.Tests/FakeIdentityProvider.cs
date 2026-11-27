using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace OcrService.Api.Tests;

/// <summary>Test-only OIDC metadata/JWKS responder. Token validation stays in the host's standard
/// JwtBearer middleware; this class only serves public keys and mints synthetic tokens.</summary>
public sealed class FakeIdentityProvider : HttpMessageHandler
{
    public const string Authority = "https://idp.test/realms/ocr-svc6";
    private readonly List<RsaSecurityKey> published = [];
    private readonly string authority;
    private int requests;

    public FakeIdentityProvider(string authority = Authority)
    {
        this.authority = authority;
        Current = Rotate();
    }

    public RsaSecurityKey Current { get; private set; }
    public bool Unavailable { get; set; }
    public int Requests => Volatile.Read(ref requests);

    /// <summary>Publishes an additional key, as an IdP rotation does; earlier keys stay published.</summary>
    public RsaSecurityKey Rotate()
    {
        var key = NewKey();
        lock (published) published.Add(key);
        return Current = key;
    }

    public static RsaSecurityKey NewKey() =>
        new(RSA.Create(2048)) { KeyId = Guid.NewGuid().ToString("N") };

    public string Token(string? scope = "ocr.status.read", string audience = "ocr-service", string? issuer = null,
        RsaSecurityKey? key = null, DateTime? expires = null, DateTime? notBefore = null, string client = "ocr-svc6-acl")
    {
        var now = DateTime.UtcNow;
        var claims = new Dictionary<string, object> { ["azp"] = client };
        if (scope is not null) claims["scope"] = scope;
        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer ?? authority, Audience = audience, Subject = new ClaimsIdentity([new Claim("sub", "service-account-ocr-svc6-acl")]),
            Claims = claims, IssuedAt = now.AddSeconds(-5), NotBefore = notBefore ?? now.AddSeconds(-5),
            Expires = expires ?? now.AddMinutes(5),
            SigningCredentials = new SigningCredentials(key ?? Current, SecurityAlgorithms.RsaSha256)
        });
    }

    public static string Unsigned(string audience = "ocr-service")
    {
        var exp = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        return Base64Url("{\"alg\":\"none\",\"typ\":\"JWT\"}") + "." + Base64Url(
            $"{{\"iss\":\"{Authority}\",\"aud\":\"{audience}\",\"exp\":{exp},\"scope\":\"ocr.status.read\"}}") + ".";
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref requests);
        if (Unavailable) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var path = request.RequestUri!.AbsoluteUri;
        string? body = path switch
        {
            _ when path == authority + "/.well-known/openid-configuration" => JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["issuer"] = authority, ["jwks_uri"] = authority + "/protocol/openid-connect/certs",
                ["id_token_signing_alg_values_supported"] = new[] { "RS256" }
            }),
            _ when path == authority + "/protocol/openid-connect/certs" => Jwks(),
            _ => null
        };
        return Task.FromResult(body is null ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    private string Jwks()
    {
        lock (published)
        {
            return JsonSerializer.Serialize(new
            {
                keys = published.Select(key =>
                {
                    var parameters = key.Rsa.ExportParameters(false);
                    return new Dictionary<string, string>
                    {
                        ["kty"] = "RSA", ["use"] = "sig", ["alg"] = "RS256", ["kid"] = key.KeyId,
                        ["n"] = Base64UrlEncoder.Encode(parameters.Modulus), ["e"] = Base64UrlEncoder.Encode(parameters.Exponent)
                    };
                })
            });
        }
    }

    private static string Base64Url(string value) => Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(value));
}
