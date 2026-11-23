using System.Text.Json;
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

public sealed class JobStatusQuery(
    IJobStatusReader reader,
    EventContracts contracts,
    G5JobEventContracts g5Contracts)
{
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

        var isG5 = root.TryGetProperty("schema_id", out var schema) &&
            schema.GetString() is G5Contracts.SchemaId or G5Contracts.IntakeSchemaId or
                G5Contracts.GeneralSchemaId or G5Contracts.DocumentSchemaId or G5Contracts.MultiformatSchemaId;

        Guid storedId;
        long generation;
        string correlationId;

        if (isG5)
        {
            var identity = g5Contracts.ReadRequest(record.RequestBody);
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

                if (isG5)
                {
                    g5Contracts.ValidateBinding(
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
