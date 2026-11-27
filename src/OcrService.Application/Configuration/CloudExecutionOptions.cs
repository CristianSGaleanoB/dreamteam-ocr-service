namespace OcrService.Application.Configuration;

/// <summary>Finite submission/read scheduling, pacing and checkpoint reservation policy.</summary>
public sealed class CloudExecutionOptions
{
    /// <summary>Configuration section used to bind this options object.</summary>
    public const string SectionName = "CloudExecution";
    /// <summary>Declared Azure tier included in execution policy validation.</summary>
    public string PricingTier { get; set; } = "F0";
    /// <summary>Persisted upper bound on remote submission attempts.</summary>
    public int MaximumSubmissionAttempts { get; set; } = 3;
    /// <summary>Persisted upper bound on status and result-read calls.</summary>
    public int MaximumStatusCalls { get; set; } = 120;
    /// <summary>Persisted upper bound on retryable provider read failures.</summary>
    public int MaximumReadFailures { get; set; } = 6;
    /// <summary>Maximum buffered Azure JSON response size, in bytes.</summary>
    public int MaximumJsonBytes { get; set; } = 8_388_608;
    /// <summary>Minimum ordinary remote polling interval, in seconds.</summary>
    public double PollIntervalSeconds { get; set; } = 2;
    /// <summary>Initial retry scheduling delay, in seconds.</summary>
    public double InitialBackoffSeconds { get; set; } = 2;
    /// <summary>Upper bound on computed backoff before Retry-After and deadline handling.</summary>
    public double MaximumBackoffSeconds { get; set; } = 30;
    /// <summary>Checkpoint capacity reserved before provider execution, in bytes.</summary>
    public long ReservationBytes { get; set; } = 67_108_864;
    /// <summary>Whether new cloud submissions must be deferred while retained work remains recoverable.</summary>
    public bool SubmissionPaused { get; set; } = true;
    /// <summary>Non-secret credential generation included in the measured execution configuration.</summary>
    public int CredentialRevision { get; set; } = 1;
    /// <summary>Per-resource admission bound enforced by the shared cloud request gate.</summary>
    public int MaximumInFlightOperations { get; set; } = 1;
    /// <summary>Minimum resource-wide spacing between submission reservations, in seconds.</summary>
    public double SubmissionIntervalSeconds { get; set; } = 1;
    /// <summary>Minimum resource-wide spacing between status/result-read reservations, in seconds.</summary>
    public double ReadIntervalSeconds { get; set; } = 1;
    /// <summary>Checks the configured paths, identities and finite limits required by this options boundary without contacting external services.</summary>
    /// <returns>True when the documented configuration constraints hold without external service qualification.</returns>
    public bool IsValid() => PricingTier is "F0" or "S0" && MaximumSubmissionAttempts is > 0 and <= 10 &&
        MaximumStatusCalls is > 0 and <= 3600 && MaximumReadFailures is > 0 and <= 100 && MaximumJsonBytes > 0 &&
        ReservationBytes > 0 && CredentialRevision > 0 && MaximumInFlightOperations is > 0 and <= 32 &&
        double.IsFinite(SubmissionIntervalSeconds) && SubmissionIntervalSeconds is >= 1 and <= 3600 &&
        double.IsFinite(ReadIntervalSeconds) && ReadIntervalSeconds is >= 1 and <= 3600 &&
        double.IsFinite(PollIntervalSeconds) && PollIntervalSeconds is >= 1 and <= 3600 &&
        double.IsFinite(InitialBackoffSeconds) && InitialBackoffSeconds >= PollIntervalSeconds &&
        double.IsFinite(MaximumBackoffSeconds) && MaximumBackoffSeconds >= InitialBackoffSeconds && MaximumBackoffSeconds <= 3600;
}
