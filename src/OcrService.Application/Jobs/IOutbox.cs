namespace OcrService.Application.Jobs;

public sealed record PendingOutcome(JobKey Job, Guid EventId, string Body);

/// <summary>Read and confirmation boundary only; publication and its retry policy belong to SVC-5.</summary>
public interface IOutbox
{
    Task<IReadOnlyList<PendingOutcome>> ReadPendingAsync(int limit, CancellationToken cancellationToken = default);
    Task<bool> ConfirmPublishedAsync(Guid eventId, CancellationToken cancellationToken = default);
}
