using System.Text;
using System.Text.Json;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;
using OcrService.Application.Jobs;
using OcrService.Application.Providers;

namespace OcrService.Infrastructure.Engines.AzureDocumentIntelligence;

/// <summary>Connects independent cloud preparation and durable recognition to the shared OCR job pipeline.</summary>
/// <remarks>Text, Office and mail routes may finish through extraction/conversion without an Azure call. Recognition retains policy identity, original deadline and consumed counters across invocations. F0 preparation enforces the implemented byte/page bounds. No Azure-to-local fallback is provided.</remarks>
/// <param name="store">Service-owned durable provider-checkpoint boundary.</param>
/// <param name="execution">Durable cloud state-machine driver for submission, polling and result retrieval.</param>
/// <param name="preparation">Independent cloud input preparation boundary.</param>
/// <param name="tools">Bounded document utilities that do not initialize a local OCR engine.</param>
/// <param name="dependencies">Dedicated bounded extraction and conversion adapters.</param>
/// <param name="artifacts">Artifact adapter used under live request holds.</param>
/// <param name="binding">Immutable provider, resource, model and API identity.</param>
/// <param name="options">Cloud submission controls, persisted attempt budgets, scheduling and checkpoint capacity limits.</param>
/// <param name="documents">Provider-neutral finite document-processing limits.</param>
public sealed class AzureProviderExecution(IProviderExecutionStore store, CloudDocumentExecution execution,
    CloudDocumentPreparation preparation, CloudDocumentTools tools, DocumentDependencies dependencies,
    CloudPdfArtifacts artifacts, ProviderExecutionBinding binding, CloudExecutionOptions options,
    DocumentProcessingOptions documents) : IProviderExecution
{
    /// <summary>Advances one retained cloud execution with correlation telemetry and bounded output-error classification.</summary>
    /// <param name="lease">Live fenced execution ownership for the request generation.</param>
    /// <param name="input">Original document bytes and their declared media type.</param>
    /// <param name="requested">Saved effective OCR and document options.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding validated text, optional archive bytes and available extraction evidence; no canonical document is applied.</returns>
    /// <exception cref="ProviderDeferredException">A saved due time, paused submission or lost lease requires a later execution step.</exception>
    /// <exception cref="OcrProcessingException">Preparation, provider state or result qualification fails with a safe processing classification.</exception>
    /// <exception cref="OperationCanceledException">The supplied cancellation token cancels this execution step.</exception>
    public async Task<OcrResult> AdvanceAsync(ExecutionLease lease, OcrInput input, OcrOptions requested, CancellationToken ct)
    {
        using var activity = AzureProviderTelemetry.Activities.StartActivity("cloud.advance");
        activity?.SetTag("correlation_id", requested.Document?.CorrelationId);
        activity?.SetTag("request_id", lease.Job.RequestId);
        try { return await AdvanceCoreAsync(lease, input, requested, ct); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or ArgumentException or
            InvalidOperationException or FormatException or OverflowException or System.Text.RegularExpressions.RegexMatchTimeoutException or
            System.Xml.XmlException or TimeZoneNotFoundException or InvalidTimeZoneException or PaperlessAcl.Contracts.ContractException)
        { throw new OcrProcessingException("processing_failed", "OCR_CLOUD_INVALID_OUTPUT", false, error); }
    }

    /// <summary>Initializes or resumes provider state, prepares documents, honors submission pause and reconstructs qualified results.</summary>
    /// <param name="lease">Live fenced execution ownership for the request generation.</param>
    /// <param name="input">Original document bytes and their declared media type.</param>
    /// <param name="requested">Saved effective OCR and document options.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding validated text, optional archive bytes and available extraction evidence; no canonical document is applied.</returns>
    private async Task<OcrResult> AdvanceCoreAsync(ExecutionLease lease, OcrInput input, OcrOptions requested, CancellationToken ct)
    {
        var state = await store.ReadAsync(lease.Job, ct);
        if (state is null)
        {
            var begun = await store.BeginAsync(lease, binding, new(options.MaximumSubmissionAttempts, options.MaximumStatusCalls,
                options.MaximumReadFailures), options.ReservationBytes, ct);
            if (begun.Disposition == ProviderWriteDisposition.CapacityUnavailable)
                throw new OcrProcessingException("processing_failed", "OCR_CLOUD_STORAGE_CAPACITY", true);
            state = Require(begun);
        }
        if (state.Binding != binding) throw new OcrProcessingException("unsupported_profile", "OCR_CLOUD_POLICY_UNAVAILABLE", false);
        if (state.Progress.Phase == ProviderExecutionPhase.Preparing && state.Deadline > DateTimeOffset.UtcNow)
        {
            try
            {
                var prepared = await preparation.PrepareAsync(input, requested, tools, dependencies, ct,
                    options.PricingTier == "F0" ? 4_000_000 : documents.MaximumInputBytes);
                if (prepared.Completed is { } completed)
                {
                    completed = await artifacts.FinalizeAsync(completed, requested, false, ct);
                    state = Require(await store.SaveAsync(lease, state.Revision, state.Progress with { Phase = ProviderExecutionPhase.ResultReady },
                        ResultPayloads(completed, prepared.Evidence), false, ct));
                }
                else
                {
                    if (prepared.Evidence.SearchablePdf) artifacts.ValidateIntent(requested);
                    var length = prepared.PreparedInput?.Length ?? input.Content.Length;
                    if (options.PricingTier == "F0" && (length > 4_000_000 || prepared.Evidence.ExpectedPages.Length > 2) ||
                        length > documents.MaximumInputBytes)
                        throw new OcrProcessingException("unsupported_profile", "OCR_CLOUD_TIER_LIMIT", false);
                    List<ProviderPayloadWrite> payloads = [new(ProviderPayloadKind.PreparedEvidence, JsonSerializer.SerializeToUtf8Bytes(prepared.Evidence))];
                    if (prepared.PreparedInput is not null) payloads.Add(new(ProviderPayloadKind.PreparedInput, prepared.PreparedInput));
                    state = Require(await store.SaveAsync(lease, state.Revision, state.Progress with { Phase = ProviderExecutionPhase.Prepared }, payloads, false, ct));
                }
            }
            catch (OcrProcessingException error) when (error.Retryable && state.Progress.ReadFailures + 1 < state.Limits.MaximumReadFailures)
            {
                var now = DateTimeOffset.UtcNow;
                var delay = TimeSpan.FromSeconds(Math.Min(options.MaximumBackoffSeconds,
                    options.InitialBackoffSeconds * Math.Pow(2, Math.Min(state.Progress.ReadFailures, 20))));
                _ = Require(await store.SaveAsync(lease, state.Revision, state.Progress with
                {
                    ReadFailures = state.Progress.ReadFailures + 1, LastFailure = ProviderExecutionFailure.ProviderUnavailable,
                    NextDueAt = now + delay > state.Deadline ? state.Deadline : now + delay
                }, [], true, ct));
                throw new ProviderDeferredException();
            }
            catch (OcrProcessingException)
            {
                _ = Require(await store.SaveAsync(lease, state.Revision, state.Progress with { Phase = ProviderExecutionPhase.Failed,
                    LastFailure = ProviderExecutionFailure.UnsupportedContent }, [], false, ct));
                throw;
            }
        }
        if (options.SubmissionPaused && state.Progress.Phase is ProviderExecutionPhase.Prepared or ProviderExecutionPhase.Rejected)
        {
            var now = DateTimeOffset.UtcNow;
            if (state.Deadline > now)
            {
                _ = Require(await store.SaveAsync(lease, state.Revision, state.Progress with { NextDueAt =
                    state.Deadline < now.AddSeconds(options.PollIntervalSeconds) ? state.Deadline : now.AddSeconds(options.PollIntervalSeconds) }, [], true, ct));
                throw new ProviderDeferredException();
            }
        }
        var result = await execution.AdvanceAsync(lease, input.Content, ct);
        state = result.Execution;
        if (result.Disposition is CloudAdvanceDisposition.Deferred or CloudAdvanceDisposition.LeaseLost) throw new ProviderDeferredException();
        if (result.Disposition != CloudAdvanceDisposition.ResultReady)
            throw new OcrProcessingException(state.Progress.LastFailure == ProviderExecutionFailure.DeadlineExceeded ? "deadline_exceeded" : "processing_failed",
                result.Disposition == CloudAdvanceDisposition.SubmissionUnknown ? "OCR_CLOUD_SUBMISSION_UNKNOWN" : "OCR_CLOUD_" +
                (state.Progress.LastFailure?.ToString().ToUpperInvariant() ?? "FAILED"), false);
        var evidence = JsonSerializer.Deserialize<CloudPreparationCheckpoint>(await store.ReadPayloadAsync(lease.Job, ProviderPayloadKind.ResultEvidence, ct))
            ?? throw CloudDocumentTools.Invalid();
        var text = new UTF8Encoding(false, true).GetString(await store.ReadPayloadAsync(lease.Job, ProviderPayloadKind.ResultText, ct));
        var pdf = state.Payloads.Any(p => p.Kind == ProviderPayloadKind.ResultPdf)
            ? await store.ReadPayloadAsync(lease.Job, ProviderPayloadKind.ResultPdf, ct) : null;
        if (evidence.Finalized) return new(text, pdf, evidence.Extraction);
        var output = new OcrResult(text, pdf, evidence.Extraction);
        var total = evidence.Extraction?.SourcePageCount ?? evidence.Extraction?.SourceFrameCount ?? evidence.ExpectedPages.Length;
        if (evidence.ExpectedPages.Length < total)
        {
            var originalPdf = input.MediaType == "application/pdf" ? input.Content
                : await store.ReadPayloadAsync(lease.Job, ProviderPayloadKind.PreparedInput, ct);
            output = await artifacts.CompleteSelectionAsync(output, originalPdf, evidence.ExpectedPages.Length, ct);
        }
        try { return await artifacts.FinalizeAsync(output, requested, state.Progress.OperationId is not null, ct); }
        catch (OcrProcessingException error) when (error.Retryable && state.Progress.ReadFailures + 1 < state.Limits.MaximumReadFailures)
        {
            var now = DateTimeOffset.UtcNow;
            var due = now.AddSeconds(Math.Min(options.MaximumBackoffSeconds,
                options.InitialBackoffSeconds * Math.Pow(2, Math.Min(state.Progress.ReadFailures, 20))));
            _ = Require(await store.SaveAsync(lease, state.Revision, state.Progress with { ReadFailures = state.Progress.ReadFailures + 1,
                LastFailure = ProviderExecutionFailure.ProviderUnavailable, NextDueAt = due > state.Deadline ? state.Deadline : due }, [], true, ct));
            throw new ProviderDeferredException();
        }
    }

    /// <summary>Requires a successful checkpoint write; lease/revision loss defers and unavailable capacity remains a storage failure.</summary>
    /// <param name="result">Fenced provider-store write disposition and retained checkpoint.</param>
    /// <returns>The positively retained provider checkpoint; unsuccessful writes defer or fail.</returns>
    private static ProviderExecutionSnapshot Require(ProviderWriteResult result) => result.Disposition switch
    {
        ProviderWriteDisposition.Applied or ProviderWriteDisposition.Duplicate => result.Execution ?? throw new InvalidDataException(),
        ProviderWriteDisposition.Conflict or ProviderWriteDisposition.LeaseLost => throw new ProviderDeferredException(),
        _ => throw new OcrStorageException(StorageFailureKind.Unavailable)
    };
    /// <summary>Builds immutable text, extraction-evidence and optional PDF checkpoints for a fully finalized non-recognition result.</summary>
    /// <param name="result">Extracted text, optional archive bytes and document-extraction evidence.</param>
    /// <param name="evidence">Retained preparation and extraction evidence used to qualify resumed results.</param>
    /// <returns>Immutable text/evidence and optional PDF payloads for checkpoint persistence.</returns>
    private static IReadOnlyList<ProviderPayloadWrite> ResultPayloads(OcrResult result, CloudPreparationCheckpoint evidence)
    {
        List<ProviderPayloadWrite> payloads = [new(ProviderPayloadKind.ResultText, Encoding.UTF8.GetBytes(result.Text)),
            new(ProviderPayloadKind.ResultEvidence, JsonSerializer.SerializeToUtf8Bytes(evidence with { Extraction = result.Extraction, Finalized = true }))];
        if (result.Archive is not null) payloads.Add(new(ProviderPayloadKind.ResultPdf, result.Archive));
        return payloads;
    }
}
