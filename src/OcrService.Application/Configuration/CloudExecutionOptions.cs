namespace OcrService.Application.Configuration;

public sealed class CloudExecutionOptions
{
    public const string SectionName = "CloudExecution";
    public string PricingTier { get; set; } = "F0";
    public int MaximumSubmissionAttempts { get; set; } = 3;
    public int MaximumStatusCalls { get; set; } = 120;
    public int MaximumReadFailures { get; set; } = 6;
    public int MaximumJsonBytes { get; set; } = 8_388_608;
    public double PollIntervalSeconds { get; set; } = 2;
    public double InitialBackoffSeconds { get; set; } = 2;
    public double MaximumBackoffSeconds { get; set; } = 30;
    public long ReservationBytes { get; set; } = 67_108_864;
    public bool SubmissionPaused { get; set; } = true;
    public int CredentialRevision { get; set; } = 1;
    public int MaximumInFlightOperations { get; set; } = 1;
    public double SubmissionIntervalSeconds { get; set; } = 1;
    public double ReadIntervalSeconds { get; set; } = 1;
    public bool IsValid() => PricingTier is "F0" or "S0" && MaximumSubmissionAttempts is > 0 and <= 10 &&
        MaximumStatusCalls is > 0 and <= 3600 && MaximumReadFailures is > 0 and <= 100 && MaximumJsonBytes > 0 &&
        ReservationBytes > 0 && CredentialRevision > 0 && MaximumInFlightOperations is > 0 and <= 32 &&
        double.IsFinite(SubmissionIntervalSeconds) && SubmissionIntervalSeconds is >= 1 and <= 3600 &&
        double.IsFinite(ReadIntervalSeconds) && ReadIntervalSeconds is >= 1 and <= 3600 &&
        double.IsFinite(PollIntervalSeconds) && PollIntervalSeconds is >= 1 and <= 3600 &&
        double.IsFinite(InitialBackoffSeconds) && InitialBackoffSeconds >= PollIntervalSeconds &&
        double.IsFinite(MaximumBackoffSeconds) && MaximumBackoffSeconds >= InitialBackoffSeconds && MaximumBackoffSeconds <= 3600;
}
