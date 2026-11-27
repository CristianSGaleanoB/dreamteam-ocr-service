using OcrEventContracts = PaperlessAcl.Contracts.G5Contracts;
using System.Text.Json;
using PaperlessAcl.Contracts;

namespace OcrService.Application.Jobs;

/// <summary>Payload-free diagnostic interpretation of durable job state.</summary>
public enum DiagnosticJobState {
    /// <summary>The service has admitted work but has no current processing lease.</summary>
    Pending,
    /// <summary>The job has an execution lease.</summary>
    Processing,
    /// <summary>The bound terminal event reports processing success.</summary>
    Completed,
    /// <summary>The bound terminal event reports processing failure.</summary>
    Failed }

/// <summary>Diagnostic projection of a service job. It deliberately carries no recognized text,
/// artifact reference, options, manifest or anything the monolith could use as a result or as
/// authority to apply; completion is only ever delivered through the durable outcome event.</summary>
/// <param name="RequestId">Stable integration request identifier.</param>
/// <param name="AttemptGeneration">Positive attempt generation for this request.</param>
/// <param name="State">Service processing state.</param>
/// <param name="CorrelationId">Correlation identity propagated across component boundaries.</param>
/// <param name="FailureCategory">Safe terminal failure category, when present.</param>
/// <param name="FailureCode">Safe terminal failure code, when present.</param>
/// <param name="CreatedAt">Original durable creation timestamp.</param>
/// <param name="UpdatedAt">Most recent durable update timestamp.</param>
public sealed record JobStatus(Guid RequestId, long AttemptGeneration, DiagnosticJobState State, string CorrelationId,
    string? FailureCategory, string? FailureCode, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>Service-owned storage projection used to derive diagnostic status without returning result artifacts.</summary>
/// <param name="Key">Request and generation identifying the retained job.</param>
/// <param name="RequestBody">Canonical retained request envelope.</param>
/// <param name="State">Service processing state.</param>
/// <param name="OutcomeBody">Immutable terminal event, when committed.</param>
/// <param name="CreatedAt">Original durable creation timestamp.</param>
/// <param name="UpdatedAt">Most recent durable update timestamp.</param>
public sealed record JobStatusRecord(JobKey Key, string RequestBody, JobState State, string? OutcomeBody,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>Read-only access to the service's own job records; never mutates leases or outcomes.</summary>
public interface IJobStatusReader
{
    /// <summary>Returns the highest attempt generation stored for the request, or null.</summary>
    /// <param name="requestId">Stable request identifier retained across delivery and recovery.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the highest stored generation and its diagnostic evidence, or null.</returns>
    Task<JobStatusRecord?> ReadLatestAsync(Guid requestId, CancellationToken cancellationToken);
}

/// <summary>Validates stored event identity and projects a job into safe diagnostic status.</summary>
/// <param name="reader">Read-only service job projection used to retrieve the latest retained generation.</param>
/// <param name="contracts">Validated event-contract boundary.</param>
/// <param name="ocrContracts">Versioned processing-event validation boundary.</param>
public sealed class JobStatusQuery(
    IJobStatusReader reader,
    EventContracts contracts,
    OcrJobEventContracts ocrContracts)
{
    /// <summary>Reads the latest generation, validates request/outcome binding and returns status without recognized content.</summary>
    /// <param name="requestId">Stable request identifier retained across delivery and recovery.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding payload-free latest-generation status, or null when the request is unknown.</returns>
    public async Task<JobStatus?> GetAsync(
        Guid requestId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var record = await reader.ReadLatestAsync(
            requestId, cancellationToken);

        if (record is null) return null;

        using var document = JsonDocument.Parse(record.RequestBody);
        var root = document.RootElement;

        var isOcrEvent = root.TryGetProperty("schema_id", out var schema) &&
            schema.GetString() is OcrEventContracts.SchemaId or OcrEventContracts.IntakeSchemaId or
                OcrEventContracts.GeneralSchemaId or OcrEventContracts.DocumentSchemaId or OcrEventContracts.MultiformatSchemaId;

        Guid storedId;
        long generation;
        string correlationId;

        if (isOcrEvent)
        {
            var identity = ocrContracts.ReadRequest(record.RequestBody);
            storedId = identity.Job.RequestId;
            generation = identity.Job.Generation;
            correlationId = root.GetProperty("correlation_id").GetString()!;
        }
        else
        {
            var request = contracts.Read(record.RequestBody);
            storedId = Guid.Parse(request.RequestId);
            generation = request.AttemptGeneration;
            correlationId = request.CorrelationId;
        }

        if (record.Key.RequestId != requestId ||
            storedId != requestId ||
            generation != record.Key.Generation)
        {
            throw new InvalidDataException(
                "Stored OCR job does not match the requested identity.");
        }

        var state = DiagnosticJobState.Pending;
        string? category = null;
        string? code = null;

        switch (record.State)
        {
            case JobState.Pending:
                state = DiagnosticJobState.Pending;
                break;

            case JobState.Leased:
                state = DiagnosticJobState.Processing;
                break;

            case JobState.Completed:
                if (record.OutcomeBody is null)
                    throw new InvalidDataException(
                        "Completed OCR job has no outcome.");

                if (isOcrEvent)
                {
                    ocrContracts.ValidateBinding(
                        record.RequestBody, record.OutcomeBody);

                    using var outcome = JsonDocument.Parse(record.OutcomeBody);
                    var result = outcome.RootElement;

                    var eventType = result.GetProperty("event_type").GetString();

                    if (eventType == "OcrCompleted")
                    {
                        state = DiagnosticJobState.Completed;
                    }
                    else if (eventType == "OcrFailed")
                    {
                        state = DiagnosticJobState.Failed;

                        var payload = result.GetProperty("payload");
                        category = payload.TryGetProperty("category", out var c)
                            ? c.GetString() : null;
                        code = payload.TryGetProperty("safe_code", out var s)
                            ? s.GetString() : null;
                    }
                    else
                    {
                        throw new InvalidDataException(
                            "Unexpected OCR outcome type.");
                    }
                }
                else
                {
                    var outcome = contracts.Read(record.OutcomeBody);
                    EventContracts.ValidateBinding(
                        contracts.Read(record.RequestBody), outcome);

                    if (outcome.EventType == OcrProtocol.Completed)
                    {
                        state = DiagnosticJobState.Completed;
                    }
                    else if (outcome.EventType == OcrProtocol.Failed)
                    {
                        state = DiagnosticJobState.Failed;
                        category = outcome.Payload.GetProperty("category").GetString();
                        code = outcome.Payload.GetProperty("safe_code").GetString();
                    }
                    else
                    {
                        throw new InvalidDataException(
                            "Unexpected OCR outcome type.");
                    }
                }
                break;

            default:
                throw new InvalidDataException("Invalid OCR job state.");
        }

        return new JobStatus(
            requestId,
            record.Key.Generation,
            state,
            correlationId,
            category,
            code,
            record.CreatedAt,
            record.UpdatedAt);
    }
}
