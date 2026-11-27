namespace OcrService.Application.Configuration;

/// <summary>Finite durable checkpoint capacity and terminal retention settings.</summary>
public sealed record CheckpointStorageOptions
{
    /// <summary>Configuration section used to bind this options object.</summary>
    public const string SectionName = "CheckpointStorage";
    /// <summary>Aggregate retained checkpoint reservation capacity, in bytes.</summary>
    public long MaximumRetainedBytes { get; init; } = 1_073_741_824;
    /// <summary>Maximum checkpoint reservation for one execution, in bytes.</summary>
    public long MaximumBytesPerExecution { get; init; } = 67_108_864;
    /// <summary>Maximum size of one immutable checkpoint payload, in bytes.</summary>
    public int MaximumPayloadBytes { get; init; } = 20_971_520;
    /// <summary>Minimum terminal checkpoint retention before proof-gated cleanup, in seconds.</summary>
    public int TerminalRetentionSeconds { get; init; } = 86_400;

    /// <summary>Checks the configured paths, identities and finite limits required by this options boundary without contacting external services.</summary>
    /// <returns>True when the documented configuration constraints hold without external service qualification.</returns>
    public bool IsValid() => MaximumRetainedBytes > 0 && MaximumBytesPerExecution > 0 &&
        MaximumBytesPerExecution <= MaximumRetainedBytes && MaximumPayloadBytes > 0 &&
        MaximumPayloadBytes <= MaximumBytesPerExecution && MaximumPayloadBytes < 1_073_741_824 && TerminalRetentionSeconds > 0;
}
