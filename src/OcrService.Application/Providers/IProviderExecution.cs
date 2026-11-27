using OcrService.Application.Engines;
using OcrService.Application.Jobs;

namespace OcrService.Application.Providers;

/// <summary>Application boundary for advancing resumable provider execution under an existing job lease.</summary>
public interface IProviderExecution
{
    /// <summary>Advances the retained provider checkpoint and returns qualified outputs, or defers without granting acknowledgement authority.</summary>
    /// <param name="lease">Live fenced execution ownership for the request generation.</param>
    /// <param name="input">Original document bytes and their declared media type.</param>
    /// <param name="options">Saved effective recognition, image-processing and document-output options.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding validated text, optional archive bytes and available extraction evidence; no canonical document is applied.</returns>
    /// <exception cref="ProviderDeferredException">Progress must resume later or execution ownership is unavailable; this does not authorize acknowledgement.</exception>
    /// <exception cref="OcrProcessingException">The retained provider execution reports a classified processing failure.</exception>
    /// <exception cref="OperationCanceledException">The supplied cancellation token cancels this execution step.</exception>
    Task<OcrResult> AdvanceAsync(ExecutionLease lease, OcrInput input, OcrOptions options,
        CancellationToken cancellationToken);
}

/// <summary>Scheduling control flow, never a terminal processing failure or permission to ACK.</summary>
public sealed class ProviderDeferredException : Exception;
