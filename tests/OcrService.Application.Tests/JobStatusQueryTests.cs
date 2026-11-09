using System.Text.Json;
using OcrService.Application;
using OcrService.Application.Jobs;
using PaperlessAcl.Contracts;

namespace OcrService.Application.Tests;

public sealed class JobStatusQueryTests
{
    private static readonly DateTimeOffset Created = new(2026, 11, 5, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Updated = Created.AddSeconds(3);
    private readonly EventContracts contracts = new(Path.Combine(AppContext.BaseDirectory, "catalog"));

    private OcrEvent Request()
    {
        using var vectors = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "catalog/vectors/events.v1.json")));
        return contracts.Read(vectors.RootElement[0].GetProperty("instance").GetRawText());
    }

    private static JobKey Key(OcrEvent request) => new(Guid.Parse(request.RequestId), request.AttemptGeneration);

    [Theory]
    [InlineData(JobState.Pending, DiagnosticJobState.Pending)]
    [InlineData(JobState.Leased, DiagnosticJobState.Processing)]
    public async Task OpenJobsReportStateCorrelationAndTimestampsOnly(JobState stored, DiagnosticJobState expected)
    {
        var request = Request();
        var reader = new Reader(new(Key(request), contracts.Write(request), stored, null, Created, Updated));

        var status = await new JobStatusQuery(reader, contracts).GetAsync(Key(request).RequestId, CancellationToken.None);

        Assert.Equal(new JobStatus(Key(request).RequestId, request.AttemptGeneration, expected, request.CorrelationId,
            null, null, Created, Updated), status);
    }

    [Fact]
    public async Task SuccessfulOutcomeNeverExposesTextOrArtifactData()
    {
        var request = Request();
        var outcome = await new TransportTestProcessor(contracts, true).ProcessAsync(request, CancellationToken.None);
        var reader = new Reader(new(Key(request), contracts.Write(request), JobState.Completed, contracts.Write(outcome), Created, Updated));

        var status = await new JobStatusQuery(reader, contracts).GetAsync(Key(request).RequestId, CancellationToken.None);

        Assert.Equal(DiagnosticJobState.Completed, status!.State);
        Assert.Null(status.FailureCategory);
        Assert.Null(status.FailureCode);
        var serialized = JsonSerializer.Serialize(status);
        Assert.DoesNotContain("synthetic transport test", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain(request.OptionsDigest, serialized, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FailedOutcomeReportsOnlyCatalogSafeCategoryAndCode()
    {
        var request = Request();
        var outcome = await new TransportTestProcessor(contracts, true, fail: true).ProcessAsync(request, CancellationToken.None);
        var reader = new Reader(new(Key(request), contracts.Write(request), JobState.Completed, contracts.Write(outcome), Created, Updated));

        var status = await new JobStatusQuery(reader, contracts).GetAsync(Key(request).RequestId, CancellationToken.None);

        Assert.Equal(DiagnosticJobState.Failed, status!.State);
        Assert.Equal("processing_failed", status.FailureCategory);
        Assert.Equal("SYNTHETIC_FAILURE", status.FailureCode);
    }

    [Fact]
    public async Task UnknownRequestReturnsNull()
    {
        var status = await new JobStatusQuery(new Reader(null), contracts).GetAsync(Guid.NewGuid(), CancellationToken.None);
        Assert.Null(status);
    }

    [Fact]
    public async Task StoredRecordForAnotherRequestFailsClosed()
    {
        var request = Request();
        var reader = new Reader(new(Key(request), contracts.Write(request), JobState.Pending, null, Created, Updated));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new JobStatusQuery(reader, contracts).GetAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task CancellationIsPropagatedToTheReader()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new JobStatusQuery(new Reader(null), contracts).GetAsync(Guid.NewGuid(), cancelled.Token));
    }

    private sealed class Reader(JobStatusRecord? record) : IJobStatusReader
    {
        public Task<JobStatusRecord?> ReadLatestAsync(Guid requestId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(record);
        }
    }
}
