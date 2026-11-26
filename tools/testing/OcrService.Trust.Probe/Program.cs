using System.Text.Json;
using Microsoft.Extensions.Configuration;
using OcrService.Application.Configuration;
using OcrService.Infrastructure.Trust;

// Disposable, offline qualification of generated inputs using the real G3 implementation.
// Never print configuration, exception messages, paths, signatures or key material.
var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
var options = configuration.GetSection("Trust").Get<TrustOptions>();
var party = configuration["Probe:Party"] ?? TrustParties.Service;
if (options is not null && party == TrustParties.Acl)
{
    // Observe the ACL entrypoint's effective setting, including its private copy.
    options.SigningKeyPath = configuration["Acl:G5:Runtime:SigningKeyFile"] ?? options.SigningKeyPath;
}
if (options is null || !options.Enabled || !options.IsValid())
{
    Console.WriteLine("FAIL: TRUST_OPTIONS");
    return 1;
}
try
{
    if (party is not (TrustParties.Service or TrustParties.Acl))
    {
        Console.WriteLine("FAIL: PROBE_PARTY");
        return 1;
    }
    var consumer = party == TrustParties.Service ? TrustParties.Acl : TrustParties.Service;
    var registry = TrustKeyRegistry.Load(options.RegistryPath, options.RegistrySha256);
    var signer = new EventSigner(options.SigningKeyPath, options.KeyId, party, options.Environment);
    var verifier = new EventVerifier(registry, options.Environment, consumer);
    var now = DateTimeOffset.UtcNow;
    foreach (var eventType in party == TrustParties.Service
        ? new[] { "OcrCompleted", "OcrFailed" } : new[] { "DocumentReceived" })
    {
        var eventId = Guid.NewGuid().ToString();
        var requestId = Guid.NewGuid().ToString();
        var body = JsonSerializer.Serialize(new
        {
            event_type = eventType, event_id = eventId, request_id = requestId, producer = party
        });
        var sidecar = signer.Sign(body, eventType, eventId, requestId, party, consumer, now,
            party == TrustParties.Acl ? now.AddSeconds(30) : null);
        verifier.Verify(body, sidecar, now, party);
    }
    Console.WriteLine("PASS: G3 options, registry pin and signing identity round trip");
    return 0;
}
catch (TrustException error)
{
    Console.WriteLine("FAIL: " + error.Code);
    return 1;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException)
{
    Console.WriteLine("FAIL: TRUST_FILE_ACCESS");
    return 1;
}
