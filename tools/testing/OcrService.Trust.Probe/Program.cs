using System.Text.Json;
using Microsoft.Extensions.Configuration;
using OcrService.Application.Configuration;
using OcrService.Infrastructure.Trust;

// Disposable, offline qualification of generated inputs using the real G3 implementation.
// Never print configuration, exception messages, paths, signatures or key material.
var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
var options = configuration.GetSection("Trust").Get<TrustOptions>();
if (options is null || !options.Enabled || !options.IsValid())
{
    Console.WriteLine("FAIL: TRUST_OPTIONS");
    return 1;
}
try
{
    var registry = TrustKeyRegistry.Load(options.RegistryPath, options.RegistrySha256);
    var signer = new EventSigner(options.SigningKeyPath, options.KeyId, TrustParties.Service, options.Environment);
    var verifier = new EventVerifier(registry, options.Environment, TrustParties.Acl);
    var now = DateTimeOffset.UtcNow;
    foreach (var eventType in new[] { "OcrCompleted", "OcrFailed" })
    {
        var eventId = Guid.NewGuid().ToString();
        var requestId = Guid.NewGuid().ToString();
        var body = JsonSerializer.Serialize(new
        {
            event_type = eventType, event_id = eventId, request_id = requestId, producer = TrustParties.Service
        });
        var sidecar = signer.Sign(body, eventType, eventId, requestId, TrustParties.Service, TrustParties.Acl, now, null);
        verifier.Verify(body, sidecar, now, TrustParties.Service);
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
