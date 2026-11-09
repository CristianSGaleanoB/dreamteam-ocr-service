using System.Text.Json;
using PaperlessAcl.Contracts;

namespace OcrService.Application;

/// <summary>Offline transport harness processor. Never wired into the API or real OCR.
/// It has no filesystem/artifact/network/document access and creates no recognized text.</summary>
public sealed class TransportTestProcessor(EventContracts contracts, bool isolated, bool fail = false) : OcrService.Application.Messaging.ISyntheticJobProcessor
{
    public Task<OcrEvent> ProcessAsync(OcrEvent request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        contracts.Read(contracts.Write(request));
        if (IntegrationPolicy.Select("transport-test", isolated, request) != IntegrationBackend.TransportTest)
            throw new ContractException("UNSUPPORTED_PROFILE");
        var type = fail ? OcrProtocol.Failed : OcrProtocol.Completed;
        object payload = fail
            ? new { disposition = "processing_failed", category = "processing_failed", safe_code = "SYNTHETIC_FAILURE", retryable = false }
            : new { disposition = "processing_succeeded", processor_kind = "synthetic", engine_revision = "synthetic-v1",
                text = new { representation = "inline", value = "synthetic transport test; not OCR" },
                archive = new { present = false } };
        var outcome = request with
        {
            EventType = type, SchemaId = OcrProtocol.SchemaId(type), EventId = Guid.NewGuid().ToString(),
            CausationId = request.EventId, Producer = "ocr-service",
            Payload = JsonSerializer.SerializeToElement(payload)
        };
        return Task.FromResult(contracts.Read(contracts.Write(outcome)));
    }
}
