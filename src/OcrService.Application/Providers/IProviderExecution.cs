using OcrService.Application.Engines;
using OcrService.Application.Jobs;

namespace OcrService.Application.Providers;

public interface IProviderExecution
{
    Task<OcrResult> AdvanceAsync(ExecutionLease lease, OcrInput input, OcrOptions options,
        CancellationToken cancellationToken);
}

/// <summary>Scheduling control flow, never a terminal processing failure or permission to ACK.</summary>
public sealed class ProviderDeferredException : Exception;
