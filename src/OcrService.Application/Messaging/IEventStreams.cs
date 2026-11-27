using PaperlessAcl.Contracts;

namespace OcrService.Application.Messaging;

/// <summary><paramref name="Trust"/> is the optional G3 detached-signature sidecar carried beside the envelope.</summary>
/// <param name="Id">Broker delivery identity used for acknowledgement.</param>
/// <param name="Body">Immutable retained request or event body.</param>
/// <param name="DeliveryCount">Observed consumer-group delivery count.</param>
/// <param name="Trust">Optional detached signature beside the canonical envelope.</param>
public sealed record StreamDelivery(string Id, string Body, long DeliveryCount, string? Trust = null);

/// <summary>Service-side Streams boundary. Schema and database records, never a tail cursor, own correctness.</summary>
public interface IEventStreams
{
    /// <summary>Reads new or reclaimable request deliveries under the configured consumer group.</summary>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding bounded request/integration deliveries with their broker identities.</returns>
    Task<IReadOnlyList<StreamDelivery>> ReadRequestsAsync(CancellationToken cancellationToken);
    /// <summary>Acknowledges a stream entry after the caller's durable terminal or quarantine policy is satisfied.</summary>
    /// <param name="entryId">Broker entry identity to acknowledge.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    Task AcknowledgeAsync(string entryId, CancellationToken cancellationToken);
    /// <summary>Appends an outcome and returns the broker entry identity; a failed call may leave publication uncertain.</summary>
    /// <param name="body">Serialized event envelope to validate or retain.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the broker entry identity from a confirmed append; failures may leave publication uncertain.</returns>
    Task<string> PublishOutcomeAsync(string body, CancellationToken cancellationToken);
    /// <summary>Records safe rejection metadata for a delivery before the caller acknowledges it.</summary>
    /// <param name="delivery">Observed stream delivery being processed or quarantined.</param>
    /// <param name="eventId">Stable event identity used for confirmation or quarantine.</param>
    /// <param name="reason">Safe rejection classification without event content.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    Task QuarantineAsync(StreamDelivery delivery, string? eventId, string reason, CancellationToken cancellationToken);
}

/// <summary>Processes isolated transport-test envelopes without performing document OCR.</summary>
public interface ISyntheticJobProcessor
{
    /// <summary>Produces a terminal synthetic envelope for the supplied transport-test request.</summary>
    /// <param name="request">Validated request envelope to process.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding a checked synthetic terminal envelope; it does not contain genuine OCR output.</returns>
    Task<OcrEvent> ProcessAsync(OcrEvent request, CancellationToken cancellationToken);
}

/// <summary>Knowledge available after a broker operation fails.</summary>
public enum TransportFailureKind {
    /// <summary>The transport is unavailable.</summary>
    Unavailable,
    /// <summary>The caller cannot determine whether the broker accepted the operation.</summary>
    Unknown,
    /// <summary>The transport explicitly rejected the operation.</summary>
    Rejected }
/// <summary>Exposes safe broker failure classification without credentials or message content.</summary>
/// <param name="kind">Observed broker acceptance or availability failure classification.</param>
public sealed class OcrTransportException(TransportFailureKind kind) : Exception($"OCR_TRANSPORT_{kind.ToString().ToUpperInvariant()}")
{
    /// <summary>Distinguishes unavailable, uncertain and explicitly rejected transport operations.</summary>
    public TransportFailureKind Kind { get; } = kind;
}

/// <summary>Disposition of one request delivery after durable processing coordination.</summary>
public enum DeliveryDisposition {
    /// <summary>Terminal processing was recorded and the request acknowledged.</summary>
    Completed,
    /// <summary>A matching terminal request was reused and acknowledged.</summary>
    Duplicate,
    /// <summary>The delivery remains eligible for recovery.</summary>
    Pending,
    /// <summary>Safe rejection metadata was recorded and the delivery acknowledged.</summary>
    Quarantined }
/// <summary>Result of bounded outbox publication.</summary>
public enum PublicationDisposition {
    /// <summary>The broker append was confirmed.</summary>
    Published,
    /// <summary>Publication remains unconfirmed and must retain the outcome.</summary>
    Pending,
    /// <summary>Publication was explicitly rejected without an earlier uncertain send.</summary>
    Rejected }
/// <summary>Count of confirmed publications and the disposition of the bounded batch.</summary>
/// <param name="Published">Number of broker appends confirmed in this batch.</param>
/// <param name="Disposition">Classification of this bounded operation.</param>
public sealed record PublicationBatch(int Published, PublicationDisposition Disposition);
