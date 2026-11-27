namespace OcrService.Application.Configuration;

/// <summary>Bounded TLS Streams connection and consumer-group configuration.</summary>
public sealed class BrokerOptions
{
    /// <summary>Whether this optional integration capability is registered or admitted.</summary>
    public bool Enabled { get; set; }
    /// <summary>Configured service endpoint, validated before use.</summary>
    public string Endpoint { get; set; } = "";
    /// <summary>Broker role name used by this service.</summary>
    public string Username { get; set; } = "";
    /// <summary>Path to the broker credential file; the value is read only by infrastructure.</summary>
    public string PasswordFile { get; set; } = "";
    /// <summary>Path to the custom trust anchor used for broker TLS validation.</summary>
    public string CertificateAuthorityFile { get; set; } = "";
    /// <summary>Expected broker TLS server name.</summary>
    public string ServerName { get; set; } = "";
    /// <summary>Exact stream from which processing requests are consumed.</summary>
    public string RequestStream { get; set; } = "";
    /// <summary>Exact stream to which terminal outcomes are appended.</summary>
    public string OutcomeStream { get; set; } = "";
    /// <summary>Exact stream used for safe quarantine metadata.</summary>
    public string DeadLetterStream { get; set; } = "";
    /// <summary>Consumer group owning pending request deliveries.</summary>
    public string RequestGroup { get; set; } = "";
    /// <summary>Consumer identity also used as the job lease owner.</summary>
    public string ConsumerName { get; set; } = "";
    /// <summary>Bounded broker command timeout, in milliseconds.</summary>
    public int OperationTimeoutMilliseconds { get; set; } = 5000;
    /// <summary>Maximum stream entries returned by one bounded read.</summary>
    public int BatchSize { get; set; } = 8;
    /// <summary>Minimum pending idle time before stream redelivery is reclaimed.</summary>
    public long ReclaimAfterMilliseconds { get; set; } = 60000;

    /// <summary>Checks the configured paths, identities and finite limits required by this options boundary without contacting external services.</summary>
    /// <returns>True when the documented configuration constraints hold without external service qualification.</returns>
    public bool IsValid() => !string.IsNullOrWhiteSpace(Endpoint) &&
        !string.IsNullOrWhiteSpace(Username) && !string.IsNullOrWhiteSpace(ServerName) &&
        !string.IsNullOrWhiteSpace(PasswordFile) && !string.IsNullOrWhiteSpace(CertificateAuthorityFile) &&
        new[] { RequestStream, OutcomeStream, DeadLetterStream }.All(s =>
            !string.IsNullOrWhiteSpace(s) && s.Length <= 128) &&
        new[] { RequestStream, OutcomeStream, DeadLetterStream }.Distinct(StringComparer.Ordinal).Count() == 3 &&
        !string.IsNullOrWhiteSpace(RequestGroup) && RequestGroup.Length <= 128 &&
        !string.IsNullOrWhiteSpace(ConsumerName) && ConsumerName.Length <= 128 &&
        OperationTimeoutMilliseconds is >= 100 and <= 60000 && BatchSize is >= 1 and <= 64 &&
        ReclaimAfterMilliseconds is >= 1 and <= 3600000;
}
