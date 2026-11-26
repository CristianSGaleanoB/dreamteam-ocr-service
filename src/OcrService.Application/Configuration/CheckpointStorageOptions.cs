namespace OcrService.Application.Configuration;

public sealed record CheckpointStorageOptions
{
    public const string SectionName = "CheckpointStorage";
    public long MaximumRetainedBytes { get; init; }
    public long MaximumBytesPerExecution { get; init; }
    public int MaximumPayloadBytes { get; init; }
    public int TerminalRetentionSeconds { get; init; }

    public bool IsValid() => MaximumRetainedBytes > 0 && MaximumBytesPerExecution > 0 &&
        MaximumBytesPerExecution <= MaximumRetainedBytes && MaximumPayloadBytes > 0 &&
        MaximumPayloadBytes <= MaximumBytesPerExecution && MaximumPayloadBytes < 1_073_741_824 && TerminalRetentionSeconds > 0;
}
