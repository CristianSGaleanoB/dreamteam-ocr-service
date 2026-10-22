using PactNet.Infrastructure.Outputters;
using PactNet.Verifier;
using Xunit.Abstractions;

namespace OcrService.Contract.Provider;

// Provider side of the OcrAcl-OcrService pact (US019). It replays every
// interaction against the real OcrService.Api. Until the API implements
// POST /v1/ocr and maps failures to the agreed problem types, this test is RED
// by design: it is the acceptance test for the HTTP boundary.
public sealed class OcrServiceProviderVerificationTests(ITestOutputHelper output)
{
    [Fact]
    public void OcrService_honors_the_OcrAcl_contract()
    {
        using var host = new ProviderHost();
        var baseAddress = host.StartAndGetAddress();

        var config = new PactVerifierConfig { Outputters = [new XunitPactOutput(output)] };
        new PactVerifier("OcrService", config)
            .WithHttpEndpoint(baseAddress)
            .WithFileSource(new FileInfo(PactPaths.OcrAclPact))
            .WithProviderStateUrl(new Uri(baseAddress, ProviderStateStartupFilter.Path))
            .Verify();

        // An API error handler may map the mismatch to an otherwise expected
        // error response, so the HTTP response alone cannot detect every mismatch.
        Assert.Empty(host.MimeMismatches);
    }
}

internal sealed class XunitPactOutput(ITestOutputHelper output) : IOutput
{
    public void WriteLine(string line) => output.WriteLine(line);
}

internal static class PactPaths
{
    public static string OcrAclPact
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "OcrService.sln")))
            {
                directory = directory.Parent;
            }

            return Path.Combine(
                directory?.FullName ?? throw new InvalidOperationException("OcrService.sln was not found above the test output."),
                "contracts",
                "pacts",
                "OcrAcl-OcrService.json");
        }
    }
}
