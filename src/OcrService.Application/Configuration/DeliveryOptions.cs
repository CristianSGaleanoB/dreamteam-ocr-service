namespace OcrService.Application.Configuration;

public sealed class DeliveryOptions
{
    public int MaximumConcurrency { get; set; } = 1;
    public int PollIntervalMilliseconds { get; set; } = 250;
    public int LeaseRenewalMilliseconds { get; set; } = 10000;
    public int MaximumPendingOutcomes { get; set; } = 100;
    public int MaximumDeliveryCount { get; set; }
    public int MaximumPublicationAttempts { get; set; }
    public int PublicationBackoffMilliseconds { get; set; }

    public bool IsValid() => MaximumConcurrency is >= 1 and <= 32 &&
        PollIntervalMilliseconds is >= 10 and <= 60000 && LeaseRenewalMilliseconds is >= 10 and <= 60000 &&
        MaximumPendingOutcomes is >= 1 and <= 1000 && MaximumDeliveryCount is >= 1 and <= 100 &&
        MaximumPublicationAttempts is >= 1 and <= 5 && PublicationBackoffMilliseconds is >= 10 and <= 60000;
}
