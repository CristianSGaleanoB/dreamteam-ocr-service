namespace OcrService.Application.Jobs;

/// <summary>Immutable terminal outcome awaiting broker publication confirmation.</summary>
/// <param name="Job">Request and generation owning this record.</param>
/// <param name="EventId">Stable event identity.</param>
/// <param name="Body">Retained serialized envelope.</param>
public sealed record PendingOutcome(JobKey Job, Guid EventId, string Body);

/// <summary>Read and confirmation boundary only; publication and its retry policy belong to SVC-5.</summary>
public interface IOutbox
{
    /// <summary>Returns a bounded batch of committed outcomes not yet confirmed as published.</summary>
    /// <param name="limit">Maximum records to return.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding a bounded creation-ordered batch of committed outcomes awaiting publication confirmation.</returns>
    Task<IReadOnlyList<PendingOutcome>> ReadPendingAsync(int limit, CancellationToken cancellationToken = default);
    /// <summary>Marks the specified retained outcome published after a confirmed broker send.</summary>
    /// <param name="eventId">Stable event identity used for confirmation or quarantine.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding true when the identified outbox row exists and publication time is recorded.</returns>
    Task<bool> ConfirmPublishedAsync(Guid eventId, CancellationToken cancellationToken = default);
}
