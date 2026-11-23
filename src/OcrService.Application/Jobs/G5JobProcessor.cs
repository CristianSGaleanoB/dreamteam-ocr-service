using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OcrService.Application.Artifacts;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;
using PaperlessAcl.Contracts;

namespace OcrService.Application.Jobs;

/// <summary>Prepares a G5 outcome using already admitted work and caller-owned live I4 holds.
/// This component grants no dispatch/application authority and performs no publication, commit,
/// ACK or hold release. The caller must retain holds until its durable terminal commit succeeds.
/// An optional absolute execution deadline caps, and never extends, the canonical request budget.
/// It is intentionally not registered in the synthetic worker's composition.</summary>
public sealed class G5JobProcessor(G5Contracts contracts, IArtifactStore artifacts, IOcrProcessor processor,
    EngineOptions? engineOptions = null)
{
    public async Task<string> ProcessAsync(string requestBody, Guid outcomeEventId, string processingHolderId,
        string producerHolderId, CancellationToken cancellationToken = default, DateTimeOffset? executionDeadline = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var document = JsonDocument.Parse(contracts.Read(requestBody));
        var request = document.RootElement;
        if (request.GetProperty("event_type").GetString() != "DocumentReceived")
            throw new ContractException("OUTCOME_TYPE");
        if (outcomeEventId == Guid.Empty || outcomeEventId.ToString() == request.GetProperty("event_id").GetString())
            throw new ContractException("CAUSATION_BINDING");
        var requestId = Guid.Parse(request.GetProperty("request_id").GetString()!);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var remaining = TimeSpan.FromSeconds(request.GetProperty("payload").GetProperty("deadline_seconds").GetInt32());
        if (executionDeadline is { } expires)
        {
            var retained = expires - DateTimeOffset.UtcNow;
            if (retained < remaining) remaining = retained;
        }
        if (remaining <= TimeSpan.Zero) deadline.Cancel();
        else deadline.CancelAfter(remaining);
        string type;
        JsonNode payload;
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            var schema = request.GetProperty("schema_id").GetString()!;
            var general = G5Contracts.IsGeneralSchema(schema);
            if (engineOptions is not null && general != (engineOptions.Profile == OcrExecutionProfile.General))
                throw new OcrProcessingException("unsupported_profile", "OCR_UNSUPPORTED_PROFILE", false);
            var inputArtifact = request.GetProperty("payload").GetProperty("input");
            if (general && engineOptions is not null &&
                inputArtifact.GetProperty("byte_length").GetInt64() > engineOptions.MaximumInputBytes)
                throw new OcrProcessingException("invalid_input", "OCR_INVALID_INPUT", false);
            var input = await artifacts.ReadInputAsync(requestId, inputArtifact, processingHolderId, schema, deadline.Token);
            contracts.VerifyArtifact(inputArtifact, input, schema);
            var snapshot = request.GetProperty("snapshot");
            var options = snapshot.GetProperty("effective_options");
            var archiveIntent = snapshot.GetProperty("required_outputs").GetProperty("archive_intent").GetBoolean();
            var result = await processor.ProcessAsync(input, inputArtifact.GetProperty("media_type").GetString()!,
                new OcrOptions(
                    Mode: Enum.Parse<OcrMode>(options.GetProperty("mode").GetString()!, ignoreCase: true),
                    Pages: NullableInt(options, "pages"), ProduceArchive: archiveIntent,
                    ImageDpi: NullableInt(options, "image_dpi"), Rotate: options.GetProperty("rotate").GetBoolean(), Deskew: options.GetProperty("deskew").GetBoolean(),
                    Clean: options.GetProperty("clean").GetString() == "clean-final" ? OcrClean.CleanFinal :
                        Enum.Parse<OcrClean>(options.GetProperty("clean").GetString()!, ignoreCase: true),
                    MaxImagePixels: options.GetProperty("max_image_pixels").ValueKind == JsonValueKind.Null ? null :
                        options.GetProperty("max_image_pixels").GetDouble(),
                    Language: string.Join('+', options.GetProperty("languages").EnumerateArray().Select(language => language.GetString()!)),
                    OutputType: options.GetProperty("output_type").GetString()!,
                    RotateThreshold: options.GetProperty("rotate_threshold").GetDouble(),
                    ColorConversionStrategy: options.GetProperty("color_conversion_strategy").GetString()!,
                    Document: schema == G5Contracts.MultiformatSchemaId ? new(
                        snapshot.GetProperty("document_options").GetProperty("file_name").GetString()!,
                        snapshot.GetProperty("document_options").GetProperty("time_zone").GetString()!,
                        snapshot.GetProperty("document_options").GetProperty("mail_layout").GetInt32(),
                        snapshot.GetProperty("document_options").GetProperty("archive_policy").GetString()!,
                        request.GetProperty("correlation_id").GetString()) : null), deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            if (schema == G5Contracts.MultiformatSchemaId)
            {
                if (result.Extraction is null) throw new OcrProcessingException("processing_failed", "OCR_INVALID_OUTPUT", false);
                archiveIntent = DocumentExtraction.RequiresArchive(snapshot, result.Extraction);
            }
            if (result.Text is null || result.Text.Contains('\0') ||
                archiveIntent && (result.Archive is null || result.Archive.Length == 0) || result.Archive is { Length: 0 })
                throw new OcrProcessingException("processing_failed", "OCR_INVALID_OUTPUT", false);
            byte[] textBytes;
            try { textBytes = new UTF8Encoding(false, true).GetBytes(result.Text); }
            catch (EncoderFallbackException error)
            { throw new OcrProcessingException("processing_failed", "OCR_INVALID_OUTPUT", false, error); }
            JsonNode archivePayload = JsonSerializer.SerializeToNode(new { present = false })!;
            if (archiveIntent)
            {
                var archive = await artifacts.WriteOutputAsync(requestId, "working_archive", result.Archive!, producerHolderId, deadline.Token);
                contracts.VerifyArtifact(archive, result.Archive!);
                archivePayload = JsonSerializer.SerializeToNode(new { present = true, artifact = archive })!;
            }
            var text = await artifacts.WriteOutputAsync(requestId, "text", textBytes, producerHolderId, deadline.Token);
            contracts.VerifyArtifact(text, textBytes);
            deadline.Token.ThrowIfCancellationRequested();
            type = "OcrCompleted";
            payload = JsonSerializer.SerializeToNode(new
            {
                disposition = "processing_succeeded", processor_kind = "ocr",
                text = new { representation = "artifact", artifact = text },
                archive = archivePayload
            })!;
            if (schema == G5Contracts.MultiformatSchemaId)
            {
                if (result.Extraction is null) throw new OcrProcessingException("processing_failed", "OCR_INVALID_OUTPUT", false);
                payload["extraction"] = JsonSerializer.SerializeToNode(result.Extraction);
                payload["processor_kind"] = result.Extraction.Method == "text_extraction" ? "extraction" :
                    result.Extraction.Method == "conversion" ? "conversion" : "ocr";
            }
        }
        catch (OcrProcessingException error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            type = "OcrFailed";
            payload = Failure(error.Category, error.SafeCode, error.Retryable);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            type = "OcrFailed";
            payload = Failure("deadline_exceeded", "OCR_DEADLINE_EXCEEDED", false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        var outcome = JsonNode.Parse(request.GetRawText())!.AsObject();
        outcome["event_type"] = type;
        outcome["event_id"] = outcomeEventId.ToString();
        outcome["causation_id"] = request.GetProperty("event_id").GetString();
        outcome["producer"] = "ocr-service";
        outcome["payload"] = payload;
        var canonical = contracts.Read(outcome.ToJsonString());
        contracts.ValidateOutcome(requestBody, canonical, request.GetProperty("attempt_generation").GetInt64(),
            request.GetProperty("checksum").GetProperty("digest").GetString()!);
        return canonical;
    }

    private static JsonNode Failure(string category, string safeCode, bool retryable) => JsonSerializer.SerializeToNode(new
        { disposition = "processing_failed", category, safe_code = safeCode, retryable })!;

    private static int? NullableInt(JsonElement options, string name) =>
        options.GetProperty(name).ValueKind == JsonValueKind.Null ? null : options.GetProperty(name).GetInt32();
}
