using System.Text.Json;

using Microsoft.Extensions.Logging;

using OcrService.Application.Artifacts;
using OcrService.Application.Engines;
using OcrService.Application.Messaging;
using OcrService.Application.Jobs;
using OcrService.Infrastructure.Messaging;

namespace OcrService.EventContract.Tests;

public sealed partial class ProductionRuntimeTests
{
    [Theory]
    [InlineData(5, "local", "azure-document-intelligence", false)]
    [InlineData(6, "azure-document-intelligence", "local", false)]
    [InlineData(5, "local", "azure-document-intelligence", true)]
    [InlineData(6, "azure-document-intelligence", "local", true)]
    public async Task ProviderLogsUseRetainedRequestForAdmissionExecutionFailureAndRecovery(
        int version, string provider, string deploymentDefault, bool resumed)
    {
        var log = new ProviderLogger();
        var item = Worker("valid", version, deploymentDefault, log, execute: true);
        item.Jobs.Retained = resumed;
        item.Jobs.Revision = resumed ? 4 : 0;
        Assert.Equal(DeliveryDisposition.Completed, await item.Worker.HandleAsync(item.Message));
        Assert.Equal(4, log.Entries.Count);
        Assert.All(log.Entries, entry =>
        {
            Assert.Equal(provider, entry["Provider"]);
            Assert.Equal(1L, entry["Generation"]);
            Assert.NotNull(entry["RequestId"]);
            Assert.NotNull(entry["CorrelationId"]);
            Assert.DoesNotContain(entry.Keys, key => key.Contains("key", StringComparison.OrdinalIgnoreCase) ||
                key.Contains("token", StringComparison.OrdinalIgnoreCase) || key.Contains("body", StringComparison.OrdinalIgnoreCase));
        });
        Assert.Equal(resumed ? "Duplicate" : "Admitted", log.Entries[0]["Disposition"]!.ToString());
        Assert.Equal(resumed, log.Entries[1]["Resumed"]);
        Assert.Equal("OcrFailed", log.Entries[2]["OutcomeType"]);
        Assert.DoesNotContain(log.Entries.SelectMany(e => e.Values), value => value?.ToString()?.Contains("sensitive-test-detail", StringComparison.Ordinal) == true);
        log.Entries.Clear();
        Assert.Equal(DeliveryDisposition.Duplicate, await item.Worker.HandleAsync(item.Message));
        Assert.Equal(provider, Assert.Single(log.Entries)["Provider"]);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public async Task RejectedProviderIsNeverLoggedAsAdmittedOrExecuted(int version)
    {
        var log = new ProviderLogger();
        var item = Worker("provider-disabled", version, logger: log);
        Assert.Equal(DeliveryDisposition.Quarantined, await item.Worker.HandleAsync(item.Message));
        Assert.DoesNotContain(log.Entries, entry => entry.ContainsKey("Provider"));
        Assert.Equal(0, item.Jobs.Admissions);
    }

    [Theory]
    [InlineData(5, "local")]
    [InlineData(6, "azure-document-intelligence")]
    public async Task InterruptedExecutionLogsProviderWithoutExceptionDetails(int version, string provider)
    {
        var log = new ProviderLogger();
        var item = Worker("valid", version, logger: log, execute: true, interrupt: true);
        await Assert.ThrowsAsync<ArtifactException>(() => item.Worker.HandleAsync(item.Message));
        var entry = log.Entries.Last();
        Assert.Equal(provider, entry["Provider"]);
        Assert.Equal(nameof(ArtifactException), entry["FailureType"]);
        Assert.DoesNotContain(entry.Values, value => value?.ToString()?.Contains("sensitive-test-detail", StringComparison.Ordinal) == true);
        Assert.Empty(item.Streams.Acks);
    }

    private sealed class ProviderLogger : ILogger<OcrRequestWorker>
    {
        public List<Dictionary<string, object?>> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add(((IEnumerable<KeyValuePair<string, object?>>)state!).ToDictionary(p => p.Key, p => p.Value));
    }

    private sealed class FailingArtifacts(bool interrupt) : IArtifactStore
    {
        public Task AcquireHoldAsync(Guid id, string holder, ArtifactHoldRole role, CancellationToken ct) => Task.CompletedTask;
        public Task ReleaseHoldAsync(Guid id, string holder, CancellationToken ct) => Task.CompletedTask;
        public Task<byte[]> ReadInputAsync(Guid id, JsonElement input, string holder, CancellationToken ct) =>
            throw (interrupt ? new ArtifactException("sensitive-test-detail", true) : new OcrProcessingException("processing_failed", "OCR_ENGINE_FAILED", false,
                new InvalidOperationException("sensitive-test-detail")));
        public Task<JsonElement> WriteOutputAsync(Guid id, string role, ReadOnlyMemory<byte> content, string holder, CancellationToken ct) =>
            throw new InvalidOperationException();
    }
}
