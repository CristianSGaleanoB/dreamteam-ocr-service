using PaperlessAcl.Contracts;

namespace OcrService.Application.Jobs;

public enum DiagnosticJobState { Pending, Processing, Completed, Failed }

/// <summary>Diagnostic projection of a service job. It deliberately carries no recognized text,
/// artifact reference, options, manifest or anything the monolith could use as a result or as
/// authority to apply; completion is only ever delivered through the durable outcome event.</summary>
public sealed record JobStatus(Guid RequestId, long AttemptGeneration, DiagnosticJobState State, string CorrelationId,
    string? FailureCategory, string? FailureCode, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public sealed record JobStatusRecord(JobKey Key, string RequestBody, JobState State, string? OutcomeBody,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>Read-only access to the service's own job records; never mutates leases or outcomes.</summary>
public interface IJobStatusReader
{
    /// <summary>Returns the highest attempt generation stored for the request, or null.</summary>
    Task<JobStatusRecord?> ReadLatestAsync(Guid requestId, CancellationToken cancellationToken);
}

public sealed class JobStatusQuery(IJobStatusReader reader, EventContracts contracts)
{
    /// <summary>Stored bodies are re-validated through the pinned catalog; a record that does not
    /// match the requested identity fails closed with <see cref="InvalidDataException"/>.</summary>
    public async Task<JobStatus?> GetAsync(Guid requestId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var record = await reader.ReadLatestAsync(requestId, cancellationToken);
        if (record is null) return null;
        var request = contracts.Read(record.RequestBody);
        if (record.Key.RequestId != requestId || !Guid.TryParse(request.RequestId, out var stored) || stored != requestId ||
            request.AttemptGeneration != record.Key.Generation)
            throw new InvalidDataException("Stored OCR job does not match the requested identity.");
        var (state, category, code) = record.State switch
        {
            JobState.Pending => (DiagnosticJobState.Pending, null, null),
            JobState.Leased => (DiagnosticJobState.Processing, null, null),
            JobState.Completed => Terminal(record),
            _ => throw new InvalidDataException("Invalid OCR job state.")
        };
        return new(requestId, record.Key.Generation, state, request.CorrelationId, category, code,
            record.CreatedAt, record.UpdatedAt);
    }

    private (DiagnosticJobState, string?, string?) Terminal(JobStatusRecord record)
    {
        var outcome = contracts.Read(record.OutcomeBody ?? throw new InvalidDataException("Completed OCR job has no outcome."));
        if (outcome.EventType == OcrProtocol.Completed) return (DiagnosticJobState.Completed, null, null);
        if (outcome.EventType != OcrProtocol.Failed) throw new InvalidDataException("Unexpected OCR outcome type.");
        return (DiagnosticJobState.Failed, outcome.Payload.GetProperty("category").GetString(),
            outcome.Payload.GetProperty("safe_code").GetString());
    }
}
