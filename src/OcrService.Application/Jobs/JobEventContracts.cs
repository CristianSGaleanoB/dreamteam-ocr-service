using System.Text;
using System.Text.Json;
using PaperlessAcl.Contracts;

namespace OcrService.Application.Jobs;

public sealed record JobEventIdentity(Guid EventId, JobKey Job, string Fingerprint);

/// <summary>Explicit event-version boundary for one durable job lane. Selecting G5 does
/// not authorize traffic; default callers retain the synthetic-only validator.</summary>
public interface IJobEventContracts
{
    JobEventIdentity ReadRequest(string body);
    JobEventIdentity ReadOutcome(string body);
    void ValidateBinding(string requestBody, string outcomeBody);
}

public sealed class SyntheticJobEventContracts(EventContracts contracts) : IJobEventContracts
{
    public JobEventIdentity ReadRequest(string body)
    {
        var value = contracts.Read(body);
        if (!IntegrationPolicy.IsSynthetic(value)) throw new ContractException("SYNTHETIC_SCOPE_REQUIRED");
        return Identity(value);
    }

    public JobEventIdentity ReadOutcome(string body)
    {
        var value = contracts.Read(body);
        if (value.EventType == OcrProtocol.Request || value.Purpose != OcrPurpose.TransportTest)
            throw new ContractException("OUTBOX_BINDING");
        return Identity(value);
    }

    public void ValidateBinding(string requestBody, string outcomeBody) =>
        EventContracts.ValidateBinding(contracts.Read(requestBody), contracts.Read(outcomeBody));

    private static JobEventIdentity Identity(OcrEvent value) => new(Guid.Parse(value.EventId),
        new(Guid.Parse(value.RequestId), value.AttemptGeneration), EventContracts.Fingerprint(value));
}

public sealed class G5JobEventContracts(G5Contracts contracts) : IJobEventContracts
{
    public JobEventIdentity ReadRequest(string body)
    {
        var (value, identity) = Read(body);
        if (value.GetProperty("event_type").GetString() != "DocumentReceived")
            throw new ContractException("OUTCOME_TYPE");
        return identity;
    }

    public JobEventIdentity ReadOutcome(string body)
    {
        var (value, identity) = Read(body);
        if (value.GetProperty("event_type").GetString() == "DocumentReceived")
            throw new ContractException("OUTCOME_TYPE");
        return identity;
    }

    public void ValidateBinding(string requestBody, string outcomeBody)
    {
        var request = ReadRequest(requestBody);
        _ = ReadOutcome(outcomeBody);
        using var document = JsonDocument.Parse(requestBody);
        contracts.ValidateOutcome(requestBody, outcomeBody, request.Job.Generation,
            document.RootElement.GetProperty("checksum").GetProperty("digest").GetString()!);
    }

    private (JsonElement Value, JobEventIdentity Identity) Read(string body)
    {
        if (Encoding.UTF8.GetByteCount(body) > OcrProtocol.MaximumEventBytes)
            throw new ContractException("EVENT_TOO_LARGE");
        var canonical = contracts.Read(body);
        using var document = JsonDocument.Parse(canonical);
        var value = document.RootElement;
        return (value.Clone(), new(Guid.Parse(value.GetProperty("event_id").GetString()!),
            new(Guid.Parse(value.GetProperty("request_id").GetString()!), value.GetProperty("attempt_generation").GetInt64()),
            JsonCanonicalization.Digest(canonical)));
    }
}
