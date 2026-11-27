using OcrEventContracts = PaperlessAcl.Contracts.G5Contracts;
using System.Text;
using System.Text.Json;
using PaperlessAcl.Contracts;

using OcrService.Application.Providers;

namespace OcrService.Application.Jobs;

/// <summary>Validated event identity and canonical fingerprint, with requested provider and correlation when present.</summary>
/// <param name="EventId">Stable event identity.</param>
/// <param name="Job">Request and generation owning this record.</param>
/// <param name="Fingerprint">Digest of canonical envelope content.</param>
/// <param name="Provider">Requested provider identity retained with the event.</param>
/// <param name="CorrelationId">Correlation identity propagated across component boundaries.</param>
public sealed record JobEventIdentity(Guid EventId, JobKey Job, string Fingerprint,
    string? Provider = null, string? CorrelationId = null);

/// <summary>Explicit event-version boundary for one durable job lane. Selecting G5 does
/// not authorize traffic; default callers retain the synthetic-only validator.</summary>
public interface IJobEventContracts
{
    /// <summary>Validates a request envelope and extracts its durable identity and content fingerprint.</summary>
    /// <param name="body">Serialized event envelope to validate or retain.</param>
    /// <returns>Validated event and request-generation identity with a canonical fingerprint.</returns>
    JobEventIdentity ReadRequest(string body);
    /// <summary>Validates a terminal envelope and extracts the identity used by the outbox.</summary>
    /// <param name="body">Serialized event envelope to validate or retain.</param>
    /// <returns>Validated event and request-generation identity with a canonical fingerprint.</returns>
    JobEventIdentity ReadOutcome(string body);
    /// <summary>Rejects an outcome that does not match the retained request and generation.</summary>
    /// <param name="requestBody">Retained canonical request envelope.</param>
    /// <param name="outcomeBody">Retained terminal envelope whose binding is verified before use.</param>
    void ValidateBinding(string requestBody, string outcomeBody);
}

/// <summary>Adapts the frozen transport-test contract to durable job validation.</summary>
/// <param name="contracts">Validated event-contract boundary.</param>
public sealed class SyntheticJobEventContracts(EventContracts contracts) : IJobEventContracts
{
    /// <summary>Accepts only synthetic requests before extracting their identity.</summary>
    /// <param name="body">Serialized event envelope to validate or retain.</param>
    /// <returns>Validated event and request-generation identity with a canonical fingerprint.</returns>
    public JobEventIdentity ReadRequest(string body)
    {
        var value = contracts.Read(body);
        if (!IntegrationPolicy.IsSynthetic(value)) throw new ContractException("SYNTHETIC_SCOPE_REQUIRED");
        return Identity(value);
    }

    /// <summary>Accepts only terminal transport-test outcomes.</summary>
    /// <param name="body">Serialized event envelope to validate or retain.</param>
    /// <returns>Validated event and request-generation identity with a canonical fingerprint.</returns>
    public JobEventIdentity ReadOutcome(string body)
    {
        var value = contracts.Read(body);
        if (value.EventType == OcrProtocol.Request || value.Purpose != OcrPurpose.TransportTest)
            throw new ContractException("OUTBOX_BINDING");
        return Identity(value);
    }

    /// <summary>Checks synthetic request/outcome identity and snapshot binding.</summary>
    /// <param name="requestBody">Retained canonical request envelope.</param>
    /// <param name="outcomeBody">Retained terminal envelope whose binding is verified before use.</param>
    public void ValidateBinding(string requestBody, string outcomeBody) =>
        EventContracts.ValidateBinding(contracts.Read(requestBody), contracts.Read(outcomeBody));

    /// <summary>Projects the canonical synthetic envelope into a durable job identity.</summary>
    /// <param name="value">Validated frozen synthetic event whose durable identity is projected.</param>
    /// <returns>Validated event and request-generation identity with a canonical fingerprint.</returns>
    private static JobEventIdentity Identity(OcrEvent value) => new(Guid.Parse(value.EventId),
        new(Guid.Parse(value.RequestId), value.AttemptGeneration), EventContracts.Fingerprint(value));
}

/// <summary>Adapts versioned processing contracts to service-owned job and outbox identity.</summary>
/// <param name="contracts">Validated event-contract boundary.</param>
public sealed class OcrJobEventContracts(OcrEventContracts contracts) : IJobEventContracts
{
    /// <summary>Requires DocumentReceived and returns its validated identity.</summary>
    /// <param name="body">Serialized event envelope to validate or retain.</param>
    /// <returns>Validated event and request-generation identity with a canonical fingerprint.</returns>
    public JobEventIdentity ReadRequest(string body)
    {
        var (value, identity) = Read(body);
        if (value.GetProperty("event_type").GetString() != "DocumentReceived")
            throw new ContractException("OUTCOME_TYPE");
        return identity;
    }

    /// <summary>Requires a terminal processing event and returns its validated identity.</summary>
    /// <param name="body">Serialized event envelope to validate or retain.</param>
    /// <returns>Validated event and request-generation identity with a canonical fingerprint.</returns>
    public JobEventIdentity ReadOutcome(string body)
    {
        var (value, identity) = Read(body);
        if (value.GetProperty("event_type").GetString() == "DocumentReceived")
            throw new ContractException("OUTCOME_TYPE");
        return identity;
    }

    /// <summary>Checks the terminal event against the retained request, generation and input checksum.</summary>
    /// <param name="requestBody">Retained canonical request envelope.</param>
    /// <param name="outcomeBody">Retained terminal envelope whose binding is verified before use.</param>
    public void ValidateBinding(string requestBody, string outcomeBody)
    {
        var request = ReadRequest(requestBody);
        _ = ReadOutcome(outcomeBody);
        using var document = JsonDocument.Parse(requestBody);
        contracts.ValidateOutcome(requestBody, outcomeBody, request.Job.Generation,
            document.RootElement.GetProperty("checksum").GetProperty("digest").GetString()!);
    }

    /// <summary>Bounds and canonicalizes the envelope, preserving its requested provider and correlation identity.</summary>
    /// <param name="body">Serialized event envelope to validate or retain.</param>
    /// <returns>The cloned canonical envelope and its validated durable identity.</returns>
    private (JsonElement Value, JobEventIdentity Identity) Read(string body)
    {
        if (Encoding.UTF8.GetByteCount(body) > OcrProtocol.MaximumEventBytes)
            throw new ContractException("EVENT_TOO_LARGE");
        var canonical = contracts.Read(body);
        using var document = JsonDocument.Parse(canonical);
        var value = document.RootElement;
        return (value.Clone(), new(Guid.Parse(value.GetProperty("event_id").GetString()!),
            new(Guid.Parse(value.GetProperty("request_id").GetString()!), value.GetProperty("attempt_generation").GetInt64()),
            JsonCanonicalization.Digest(canonical),
            value.GetProperty("schema_id").GetString() == OcrEventContracts.CloudSchemaId
                ? value.GetProperty("snapshot").GetProperty("execution_policy").GetProperty("provider_id").GetString()!
                : OcrProviderPolicy.Local,
            value.GetProperty("correlation_id").GetString()));
    }
}
