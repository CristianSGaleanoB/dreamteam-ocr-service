using System.Text.Json;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;
using OcrService.Infrastructure.Contracts;
using OcrService.Infrastructure.Engines;

namespace OcrService.Behavior.Guide;

internal static class GuideComposition
{
    public static IOcrProcessor Create(Func<byte[], string, Task<OcrResult>>? engine = null)
    {
        var root = Path.Combine(AppContext.BaseDirectory, "contracts");
        var contracts = CanonicalCatalog.LoadEventContracts(root);
        if (engine is not null) return new OcrProcessor(new DelegateEngine(engine), contracts);
        using var settings = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "appsettings.json")));
        var options = settings.RootElement.GetProperty("Engine").Deserialize<EngineOptions>()!;
        options.ContractsRoot = root;
        options.ManifestPath = Path.Combine(root, "engine-manifest.json");
        return new OcrProcessor(new OcrMyPdfEngine(options, new EngineProcessRunner(options)), contracts);
    }

    private sealed class DelegateEngine(Func<byte[], string, Task<OcrResult>> engine) : IOcrEngine
    {
        public Task<OcrResult> ProcessAsync(byte[] input, OcrOptions options, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return engine(input, "application/pdf");
        }
    }
}
