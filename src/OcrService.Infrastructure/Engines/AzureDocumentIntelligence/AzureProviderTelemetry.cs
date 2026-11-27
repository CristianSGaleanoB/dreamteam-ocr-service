using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace OcrService.Infrastructure.Engines.AzureDocumentIntelligence;

/// <summary>Payload-free activity and call-counter instruments for cloud execution.</summary>
public static class AzureProviderTelemetry
{
    /// <summary>Activity source for cloud execution spans; registration/export remains host-owned.</summary>
    public static readonly ActivitySource Activities = new("OcrService.AzureDocumentIntelligence");
    /// <summary>Meter owning provider-call instrumentation.</summary>
    private static readonly Meter Meter = new("OcrService.AzureDocumentIntelligence");
    /// <summary>Counter tagged only with provider, operation, disposition and safe failure category.</summary>
    private static readonly Counter<long> Calls = Meter.CreateCounter<long>("ocr.provider.calls");
    /// <summary>Increments the provider-call counter without recording documents, response bodies or credentials.</summary>
    /// <param name="action">Fixed payload-free operation label used by provider telemetry.</param>
    /// <param name="result">Observed HTTP acceptance/status knowledge, response bytes and retry timing.</param>
    public static void Record(string action, AzureCallResult result) => Calls.Add(1,
        new KeyValuePair<string, object?>("provider", "azure-document-intelligence"),
        new KeyValuePair<string, object?>("action", action), new KeyValuePair<string, object?>("disposition", result.Disposition.ToString()),
        new KeyValuePair<string, object?>("failure", result.Failure?.ToString() ?? "none"));
}
