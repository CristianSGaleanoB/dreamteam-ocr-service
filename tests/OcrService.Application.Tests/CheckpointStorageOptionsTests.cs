using OcrService.Application.Configuration;

namespace OcrService.Application.Tests;

public sealed class CheckpointStorageOptionsTests
{
    [Fact]
    public void DefaultOptionsAreValidAndExplicitFiniteConfigurationIsAccepted()
    {
        Assert.True(new CheckpointStorageOptions().IsValid());
        Assert.True(new CheckpointStorageOptions
        { MaximumRetainedBytes = 10000, MaximumBytesPerExecution = 5000, MaximumPayloadBytes = 2000, TerminalRetentionSeconds = 60 }.IsValid());
    }

    [Fact]
    public void DefaultsMatchTheApprovedAzureOnboardingValues()
    {
        var options = new CheckpointStorageOptions();
        Assert.Equal(1_073_741_824, options.MaximumRetainedBytes);
        Assert.Equal(67_108_864, options.MaximumBytesPerExecution);
        Assert.Equal(20_971_520, options.MaximumPayloadBytes);
        Assert.Equal(86_400, options.TerminalRetentionSeconds);
    }

    [Theory]
    [InlineData(0, 5000, 2000, 60)]
    [InlineData(-1, 5000, 2000, 60)]
    [InlineData(10000, 0, 2000, 60)]
    [InlineData(10000, -1, 2000, 60)]
    [InlineData(10000, 10001, 2000, 60)]
    [InlineData(10000, 5000, 0, 60)]
    [InlineData(10000, 5000, -1, 60)]
    [InlineData(10000, 5000, 5001, 60)]
    [InlineData(10000, 5000, 2000, 0)]
    [InlineData(10000, 5000, 2000, -1)]
    public void InvalidStoragePolicyCannotBeSilentlyEnabled(long total, long execution, int payload, int retention)
    {
        Assert.False(new CheckpointStorageOptions
        { MaximumRetainedBytes = total, MaximumBytesPerExecution = execution, MaximumPayloadBytes = payload, TerminalRetentionSeconds = retention }.IsValid());
    }

    [Fact]
    public void PricingTierDoesNotDefineTheAggregateOrPerExecutionStorageBudget()
    {
        Assert.True(new CheckpointStorageOptions
        { MaximumRetainedBytes = 20_000_000_000, MaximumBytesPerExecution = 5_000_000_000, MaximumPayloadBytes = 100_000_000, TerminalRetentionSeconds = 86400 }.IsValid());
        Assert.False(new CheckpointStorageOptions
        { MaximumRetainedBytes = long.MaxValue, MaximumBytesPerExecution = long.MaxValue, MaximumPayloadBytes = 1_073_741_824, TerminalRetentionSeconds = 1 }.IsValid());
    }
}
