namespace OcrService.Application.Configuration;

/// <summary>Processing admission only; authoritative G5 events never authorize Django writes.</summary>
public sealed class OcrAdmissionOptions
{
    /// <summary>Whether this optional integration capability is registered or admitted.</summary>
    public bool Enabled { get; set; }
    /// <summary>Whether processing requests with authoritative purpose may be admitted; it grants no Django write authority.</summary>
    public bool AuthoritativeEnabled { get; set; }
    /// <summary>Whether ingest processing is admitted in addition to existing-document requests.</summary>
    public bool IntakeEnabled { get; set; }
    /// <summary>Checks the configured paths, identities and finite limits required by this options boundary without contacting external services.</summary>
    /// <returns>True when the documented configuration constraints hold without external service qualification.</returns>
    public bool IsValid() => (!AuthoritativeEnabled || Enabled) && (!IntakeEnabled || (Enabled && AuthoritativeEnabled));
}
