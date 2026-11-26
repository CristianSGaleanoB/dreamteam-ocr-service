using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace OcrService.Infrastructure.Engines.AzureDocumentIntelligence;

public static class AzureProviderTelemetry
{
    public static readonly ActivitySource Activities = new("OcrService.AzureDocumentIntelligence");
    private static readonly Meter Meter = new("OcrService.AzureDocumentIntelligence");
    private static readonly Counter<long> Calls = Meter.CreateCounter<long>("ocr.provider.calls");
    public static void Record(string action, AzureCallResult result) => Calls.Add(1,
        new KeyValuePair<string, object?>("provider", "azure-document-intelligence"),
        new KeyValuePair<string, object?>("action", action), new KeyValuePair<string, object?>("disposition", result.Disposition.ToString()),
        new KeyValuePair<string, object?>("failure", result.Failure?.ToString() ?? "none"));
}
