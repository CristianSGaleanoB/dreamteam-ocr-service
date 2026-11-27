namespace OcrService.Application.Configuration;

/// <summary>Finite worker, lease-renewal and publication policy.</summary>
public sealed class DeliveryOptions
{
    /// <summary>Upper bound on concurrently executing work within this component.</summary>
    public int MaximumConcurrency { get; set; } = 1;
    /// <summary>Delay between bounded worker or publisher iterations, in milliseconds.</summary>
    public int PollIntervalMilliseconds { get; set; } = 250;
    /// <summary>Interval between job lease renewal attempts, in milliseconds.</summary>
    public int LeaseRenewalMilliseconds { get; set; } = 10000;
    /// <summary>Outbox backlog bound used to pause request consumption.</summary>
    public int MaximumPendingOutcomes { get; set; } = 100;
    /// <summary>Delivery-attempt bound applied by the frozen synthetic execution lane.</summary>
    public int MaximumDeliveryCount { get; set; }
    /// <summary>Maximum sends in one bounded publication or replay invocation.</summary>
    public int MaximumPublicationAttempts { get; set; }
    /// <summary>Delay between unconfirmed publication attempts, in milliseconds.</summary>
    public int PublicationBackoffMilliseconds { get; set; }

    /// <summary>Checks the configured paths, identities and finite limits required by this options boundary without contacting external services.</summary>
    /// <returns>True when the documented configuration constraints hold without external service qualification.</returns>
    public bool IsValid() => MaximumConcurrency is >= 1 and <= 32 &&
        PollIntervalMilliseconds is >= 10 and <= 60000 && LeaseRenewalMilliseconds is >= 10 and <= 60000 &&
        MaximumPendingOutcomes is >= 1 and <= 1000 && MaximumDeliveryCount is >= 1 and <= 100 &&
        MaximumPublicationAttempts is >= 1 and <= 5 && PublicationBackoffMilliseconds is >= 10 and <= 60000;
}
