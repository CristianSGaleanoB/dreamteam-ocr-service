using PaperlessAcl.Contracts;

namespace OcrService.Application.Messaging;

/// <summary><paramref name="Trust"/> is the optional G3 detached-signature sidecar carried beside the envelope.</summary>
public sealed record StreamDelivery(string Id, string Body, long DeliveryCount, string? Trust = null);

/// <summary>Service-side Streams boundary. Schema and database records, never a tail cursor, own correctness.</summary>
public interface IEventStreams
{
    Task<IReadOnlyList<StreamDelivery>> ReadRequestsAsync(CancellationToken cancellationToken);
    Task AcknowledgeAsync(string entryId, CancellationToken cancellationToken);
    Task<string> PublishOutcomeAsync(string body, CancellationToken cancellationToken);
    Task QuarantineAsync(StreamDelivery delivery, string? eventId, string reason, CancellationToken cancellationToken);
}

public interface ISyntheticJobProcessor
{
    Task<OcrEvent> ProcessAsync(OcrEvent request, CancellationToken cancellationToken);
}

public enum TransportFailureKind { Unavailable, Unknown, Rejected }
public sealed class OcrTransportException(TransportFailureKind kind) : Exception($"OCR_TRANSPORT_{kind.ToString().ToUpperInvariant()}")
{
    public TransportFailureKind Kind { get; } = kind;
}

public enum DeliveryDisposition { Completed, Duplicate, Pending, Quarantined }
public enum PublicationDisposition { Published, Pending, Rejected }
public sealed record PublicationBatch(int Published, PublicationDisposition Disposition);
