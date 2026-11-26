using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using OcrService.Application.Configuration;
using OcrService.Application.Jobs;
using OcrService.Application.Providers;
using OcrService.Infrastructure.Engines.AzureDocumentIntelligence;

namespace OcrService.Engine.Integration.Tests;

public sealed class AzureRecoveryTests
{
    [Fact]
    public async Task PositiveReservationPrecedesPostAndSavedIdSurvivesCoordinatorRecreation()
    {
        using var fixture = new Fixture();
        fixture.Respond = request =>
        {
            Assert.Equal(ProviderExecutionPhase.SubmissionReserved, fixture.Store.State.Progress.Phase);
            var response = new HttpResponseMessage(HttpStatusCode.Accepted);
            response.Headers.Add("Operation-Location", fixture.OperationUrl); return response;
        };
        var submitted = await fixture.Coordinator().AdvanceAsync(fixture.Lease);
        Assert.Equal(CloudAdvanceDisposition.Deferred, submitted.Disposition);
        Assert.Equal(fixture.OperationId, fixture.Store.State.Progress.OperationId); Assert.True(fixture.Store.Released);
        fixture.Due(); fixture.Respond = _ => Json("{\"status\":\"running\"}");
        var resumed = await fixture.Coordinator().AdvanceAsync(fixture.Lease);
        Assert.Equal(CloudAdvanceDisposition.Deferred, resumed.Disposition);
        Assert.Equal(new[] { "POST", "GET" }, fixture.Methods);
        Assert.Equal(1, fixture.Store.State.Progress.SubmissionAttempts); Assert.Equal(1, fixture.Store.State.Progress.StatusCalls);
    }

    [Fact]
    public async Task CommitUncertaintyBeforePostNeverSendsAndRecoveryNeverBlindlyResubmits()
    {
        using var fixture = new Fixture(); fixture.Store.ThrowAfterReservation = true;
        await Assert.ThrowsAsync<OcrStorageException>(() => fixture.Coordinator().AdvanceAsync(fixture.Lease));
        Assert.Empty(fixture.Methods); Assert.Equal(ProviderExecutionPhase.SubmissionReserved, fixture.Store.State.Progress.Phase);
        fixture.Store.ThrowAfterReservation = false;
        Assert.Equal(CloudAdvanceDisposition.SubmissionUnknown, (await fixture.Coordinator().AdvanceAsync(fixture.Lease)).Disposition);
        Assert.Empty(fixture.Methods); Assert.True(fixture.Store.State.RequiresReview);
    }

    [Fact]
    public async Task LostPostResponseBecomesRetainedUncertaintyWithoutLocalFallback()
    {
        using var fixture = new Fixture(); fixture.Respond = _ => throw new HttpRequestException("synthetic response loss");
        Assert.Equal(CloudAdvanceDisposition.SubmissionUnknown, (await fixture.Coordinator().AdvanceAsync(fixture.Lease)).Disposition);
        Assert.Equal(CloudAdvanceDisposition.SubmissionUnknown, (await fixture.Coordinator().AdvanceAsync(fixture.Lease)).Disposition);
        Assert.Single(fixture.Methods); Assert.True(fixture.Store.State.RequiresReview); Assert.NotEmpty(fixture.Store.Payloads);
    }

    [Fact]
    public async Task CompleteReadAndPdfAreCheckpointedBeforeResultReady()
    {
        using var fixture = new Fixture(); fixture.Submitted();
        fixture.Respond = _ => Json("{\"status\":\"succeeded\",\"analyzeResult\":{\"modelId\":\"prebuilt-read\",\"apiVersion\":\"2024-11-30\",\"content\":\" synthetic text \",\"pages\":[{\"pageNumber\":1}]}}");
        Assert.Equal(CloudAdvanceDisposition.Deferred, (await fixture.Coordinator().AdvanceAsync(fixture.Lease)).Disposition);
        Assert.Equal(ProviderExecutionPhase.Retrieving, fixture.Store.State.Progress.Phase);
        Assert.Equal("synthetic text", System.Text.Encoding.UTF8.GetString(fixture.Store.Payloads[ProviderPayloadKind.ResultText]));
        fixture.Due(); fixture.Respond = _ => new(HttpStatusCode.OK) { Content = new StringContent("%PDF-synthetic", System.Text.Encoding.UTF8, "application/pdf") };
        Assert.Equal(CloudAdvanceDisposition.ResultReady, (await fixture.Coordinator().AdvanceAsync(fixture.Lease)).Disposition);
        Assert.NotEmpty(fixture.Store.Payloads[ProviderPayloadKind.ResultPdf]); Assert.Equal(new[] { "GET", "GET" }, fixture.Methods);
        Assert.Equal(CloudAdvanceDisposition.ResultReady, (await fixture.Coordinator().AdvanceAsync(fixture.Lease)).Disposition);
        Assert.Equal(2, fixture.Methods.Count);
    }

    [Fact]
    public async Task ThrottledKnownOperationUsesSavedRetryAfterAndBudgetThenFailsExplicitly()
    {
        using var fixture = new Fixture(); fixture.Submitted();
        fixture.Store.State = fixture.Store.State with { Limits = new(1, 2, 2) };
        fixture.Respond = _ => { var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests); response.Headers.Add("Retry-After", "10"); return response; };
        var start = DateTimeOffset.UtcNow;
        Assert.Equal(CloudAdvanceDisposition.Deferred, (await fixture.Coordinator().AdvanceAsync(fixture.Lease)).Disposition);
        Assert.True(fixture.Store.State.Progress.NextDueAt >= start.AddSeconds(10));
        fixture.Due();
        Assert.Equal(CloudAdvanceDisposition.Failed, (await fixture.Coordinator().AdvanceAsync(fixture.Lease)).Disposition);
        Assert.Equal(new[] { "GET", "GET" }, fixture.Methods); Assert.Equal(fixture.OperationId, fixture.Store.State.Progress.OperationId);
        Assert.Equal(2, fixture.Store.State.Progress.ReadFailures); Assert.Equal(2, fixture.Store.State.Progress.StatusCalls);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task PermanentCredentialFailuresDoNotEnterAResubmissionLoop(int status)
    {
        using var fixture = new Fixture(); fixture.Respond = _ => new((HttpStatusCode)status);
        Assert.Equal(CloudAdvanceDisposition.Failed, (await fixture.Coordinator().AdvanceAsync(fixture.Lease)).Disposition);
        Assert.Equal(CloudAdvanceDisposition.Failed, (await fixture.Coordinator().AdvanceAsync(fixture.Lease)).Disposition);
        Assert.Single(fixture.Methods);
    }

    [Fact]
    public async Task StaleLeaseCannotSendAnyProviderCall()
    {
        using var fixture = new Fixture(); fixture.Store.LoseLease = true;
        Assert.Equal(CloudAdvanceDisposition.LeaseLost, (await fixture.Coordinator().AdvanceAsync(fixture.Lease)).Disposition);
        Assert.Empty(fixture.Methods);
    }

    private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value, System.Text.Encoding.UTF8, "application/json") };
    private sealed class Fixture : IDisposable
    {
        private readonly string directory;
        public MemoryStore Store { get; }
        public ExecutionLease Lease { get; }
        public AzureDocumentClient Client { get; }
        public List<string> Methods { get; } = [];
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => throw new InvalidOperationException("Unexpected provider call.");
        public Guid OperationId { get; } = Guid.NewGuid();
        public string OperationUrl => $"https://synthetic-resource.example.test/documentintelligence/documentModels/prebuilt-read/analyzeResults/{OperationId:D}?api-version=2024-11-30";
        public Fixture()
        {
            if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            directory = Path.Combine(Path.GetTempPath(), "sd6-adi-recovery-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var key = Path.Combine(directory, "dummy-key"); File.WriteAllText(key, "dummy-offline-key"); File.SetUnixFileMode(key, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var job = new JobKey(Guid.NewGuid(), 1); Lease = new(job, Guid.NewGuid(), "synthetic-worker", DateTimeOffset.UtcNow.AddMinutes(1), 1);
            Store = new(new(job, new(new(OcrProviderPolicy.AzureDocumentIntelligence, 1, new('e', 64), new('d', 64)), "synthetic-resource", "prebuilt-read", "2024-11-30"),
                new(2, 10, 3), DateTimeOffset.UtcNow.AddSeconds(30), new(ProviderExecutionPhase.Prepared, DateTimeOffset.UtcNow.AddSeconds(-1)),
                1, 8000, 0, 4000, "stable-in", "stable-out", false, false, []));
            Store.Payloads.Add(ProviderPayloadKind.PreparedInput, "synthetic"u8.ToArray());
            Store.Payloads.Add(ProviderPayloadKind.PreparedEvidence, JsonSerializer.SerializeToUtf8Bytes(new CloudPreparationCheckpoint(1, [1], true)));
            Client = AzureDocumentClient.CreateAsync(new AzureDocumentIntelligenceOptions
            { Endpoint = "https://synthetic-resource.example.test", AllowedEndpointHosts = ["synthetic-resource.example.test"], ResourceAlias = "synthetic-resource", ApiKeyFile = key,
                SubmissionTimeoutSeconds = 5, RequestTimeoutSeconds = 5 }, new Handler(this)).GetAwaiter().GetResult();
        }
        public CloudDocumentExecution Coordinator() => new(Store, Client, new(2000, 1000), new(1000, 2000, 4000),
            new(TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(100)));
        public void Due() => Store.State = Store.State with { Progress = Store.State.Progress with { NextDueAt = DateTimeOffset.UtcNow.AddSeconds(-1) } };
        public void Submitted() => Store.State = Store.State with
        { Progress = Store.State.Progress with { Phase = ProviderExecutionPhase.Submitted, SubmissionId = Guid.NewGuid(), OperationId = OperationId, SubmissionAttempts = 1 } };
        public void Dispose() { Client.Dispose(); Directory.Delete(directory, true); }
        private sealed class Handler(Fixture fixture) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            { fixture.Methods.Add(request.Method.Method); return Task.FromResult(fixture.Respond(request)); }
        }
    }
    private sealed class MemoryStore(ProviderExecutionSnapshot initial) : IProviderExecutionStore
    {
        public ProviderExecutionSnapshot State { get; set; } = initial;
        public Dictionary<ProviderPayloadKind, byte[]> Payloads { get; } = [];
        public bool ThrowAfterReservation { get; set; }
        public bool LoseLease { get; set; }
        public bool Released { get; private set; }
        public Task<ProviderExecutionSnapshot?> ReadAsync(JobKey job, CancellationToken cancellationToken = default) => Task.FromResult<ProviderExecutionSnapshot?>(State);
        public Task<byte[]> ReadPayloadAsync(JobKey job, ProviderPayloadKind kind, CancellationToken cancellationToken = default) => Task.FromResult(Payloads[kind].ToArray());
        public Task<ProviderWriteResult> SaveAsync(ExecutionLease lease, long expectedRevision, ProviderProgress progress, IReadOnlyList<ProviderPayloadWrite> payloads, bool releaseLease = false, CancellationToken cancellationToken = default)
        {
            if (LoseLease || expectedRevision != State.Revision) return Task.FromResult(new ProviderWriteResult(ProviderWriteDisposition.LeaseLost));
            State = State with { Progress = progress, Revision = State.Revision + 1, RequiresReview = State.RequiresReview || progress.Phase == ProviderExecutionPhase.SubmissionUnknown };
            Released = releaseLease;
            foreach (var write in payloads) Payloads.Add(write.Kind, write.Content.ToArray());
            if (ThrowAfterReservation && progress.Phase == ProviderExecutionPhase.SubmissionReserved) throw new OcrStorageException(StorageFailureKind.OutcomeUnknown);
            return Task.FromResult(new ProviderWriteResult(ProviderWriteDisposition.Applied, State));
        }
        public Task<ProviderWriteResult> BeginAsync(ExecutionLease lease, ProviderExecutionBinding binding, ProviderExecutionLimits limits, long reservationBytes, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<JobKey>> ListDueAsync(int maximum, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<JobKey>> ListCleanupCandidatesAsync(int maximum, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ProviderWriteResult> MarkCleanupEligibleAsync(JobKey job, long expectedRevision, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ProviderWriteResult> CleanupAsync(JobKey job, long expectedRevision, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
