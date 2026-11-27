using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using OcrService.Application.Configuration;
using OcrService.Application.Jobs;
using OcrService.Application.Messaging;
using OcrService.Infrastructure.Messaging;
using PaperlessAcl.Contracts;

namespace OcrService.EventContract.Tests;

public sealed partial class CanonicalCatalogTests
{
    private static (JobSnapshot Job, OcrJobEventContracts Events, EventContracts Synthetic) OcrDeliveryPair()
    {
        var catalog = Path.Combine(VendoredContracts, "catalog");
        using var vectors = JsonDocument.Parse(File.ReadAllText(Path.Combine(catalog, "vectors/g5.v2.json")));
        var cases = vectors.RootElement.GetProperty("cases").EnumerateArray().ToArray();
        string Read(string id) => cases.Single(c => c.GetProperty("id").GetString() == id).GetProperty("raw").GetString()!;
        var events = new OcrJobEventContracts(new(catalog, vectors.RootElement.GetProperty("engine_digest").GetString()!));
        var request = Read("valid-request");
        var outcome = Read("valid-completed");
        return (new(events.ReadRequest(request).Job, request, JobState.Completed, 2, null, outcome), events, new(catalog));
    }

    private static DeliveryOptions OcrDeliveryPolicy() => new()
        { MaximumPublicationAttempts = 3, MaximumDeliveryCount = 3, PublicationBackoffMilliseconds = 10 };

    [Theory]
    [InlineData(5, "local")]
    [InlineData(6, "azure-document-intelligence")]
    public async Task Ocr_success_publication_logs_provider_from_retained_outcome(int version, string provider)
    {
        var catalog = Path.Combine(VendoredContracts, "catalog");
        using var vector = JsonDocument.Parse(File.ReadAllText(Path.Combine(catalog, $"vectors/g5.v{version}.json")));
        var body = vector.RootElement.GetProperty("request");
        var events = new OcrJobEventContracts(new(catalog, vector.RootElement.GetProperty("engine_digest").GetString()!,
            vector.RootElement.GetProperty("multiformat_engine_digest").GetString(),
            version == 6 ? [new(new(provider, 1, vector.RootElement.GetProperty("policy_manifest_digest").GetString()!),
                body.GetProperty("snapshot").GetProperty("engine_manifest").GetProperty("digest").GetString()!)] : null));
        var job = new JobSnapshot(events.ReadRequest(body.GetRawText()).Job, body.GetRawText(), JobState.Completed, 2, null,
            vector.RootElement.GetProperty("completed").GetRawText());
        var log = new PublicationLogger();
        var publisher = new OcrOutboxPublisher(new OcrDeliveryStreams(), new OcrDeliveryOutbox(job, events), new(catalog),
            OcrDeliveryPolicy(), log, events);
        Assert.Equal(PublicationDisposition.Published, (await publisher.PublishBatchAsync()).Disposition);
        Assert.Equal(provider, log.State["Provider"]);
        Assert.Equal(body.GetProperty("correlation_id").GetString(), log.State["CorrelationId"]);
        Assert.Equal(job.Key.RequestId, log.State["RequestId"]);
        Assert.Equal(job.Key.Generation, log.State["Generation"]);
    }

    private sealed class PublicationLogger : ILogger<OcrOutboxPublisher>
    {
        public Dictionary<string, object?> State { get; private set; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            State = ((IEnumerable<KeyValuePair<string, object?>>)state!).ToDictionary(p => p.Key, p => p.Value);
    }

    [Fact]
    public async Task Ocr_replay_publishes_exact_stored_bytes_without_execution_or_job_mutation()
    {
        var pair = OcrDeliveryPair();
        var streams = new OcrDeliveryStreams();
        var replay = new StoredOutcomeReplay(new OcrReadOnlyJobs(pair.Job), streams, pair.Synthetic,
            OcrDeliveryPolicy(), _ => { }, pair.Events);
        Assert.Equal(ReplayDisposition.Published, await replay.ReplayAsync(pair.Job.Key, Guid.NewGuid()));
        Assert.Equal([pair.Job.OutcomeBody!], streams.Bodies);
    }

    [Fact]
    public async Task Ocr_replay_keeps_lost_confirmation_uncertain_after_later_rejection()
    {
        var pair = OcrDeliveryPair();
        var streams = new OcrDeliveryStreams();
        streams.Failures.Enqueue(TransportFailureKind.Unknown);
        streams.Failures.Enqueue(TransportFailureKind.Rejected);
        var replay = new StoredOutcomeReplay(new OcrReadOnlyJobs(pair.Job), streams, pair.Synthetic,
            OcrDeliveryPolicy(), _ => { }, pair.Events);
        Assert.Equal(ReplayDisposition.Pending, await replay.ReplayAsync(pair.Job.Key, Guid.NewGuid()));
        Assert.Equal(2, streams.Bodies.Count);
        Assert.All(streams.Bodies, body => Assert.Equal(pair.Job.OutcomeBody, body));
    }

    [Fact]
    public async Task Ocr_replay_rejects_mismatched_outcome_without_publication()
    {
        var pair = OcrDeliveryPair();
        var changed = JsonNode.Parse(pair.Job.OutcomeBody!)!;
        changed["correlation_id"] = Guid.NewGuid().ToString();
        var streams = new OcrDeliveryStreams();
        var replay = new StoredOutcomeReplay(new OcrReadOnlyJobs(pair.Job with { OutcomeBody = changed.ToJsonString() }),
            streams, pair.Synthetic, OcrDeliveryPolicy(), _ => { }, pair.Events);
        await Assert.ThrowsAsync<ContractException>(() => replay.ReplayAsync(pair.Job.Key, Guid.NewGuid()));
        Assert.Empty(streams.Bodies);
    }

    [Fact]
    public async Task Ocr_outbox_confirms_only_after_publication_returns()
    {
        var pair = OcrDeliveryPair();
        var calls = new List<string>();
        var streams = new OcrDeliveryStreams { Calls = calls };
        var outbox = new OcrDeliveryOutbox(pair.Job, pair.Events) { Calls = calls };
        var publisher = new OcrOutboxPublisher(streams, outbox, pair.Synthetic, OcrDeliveryPolicy(),
            NullLogger<OcrOutboxPublisher>.Instance, pair.Events);
        Assert.Equal(PublicationDisposition.Published, (await publisher.PublishBatchAsync()).Disposition);
        Assert.Equal(["publish", "confirm"], calls);
        Assert.Equal(pair.Job.OutcomeBody, Assert.Single(streams.Bodies));
        Assert.True(outbox.Confirmed);
    }

    [Fact]
    public async Task Ocr_outbox_retains_pending_work_when_all_publications_are_uncertain()
    {
        var pair = OcrDeliveryPair();
        var streams = new OcrDeliveryStreams();
        for (var i = 0; i < 3; i++) streams.Failures.Enqueue(TransportFailureKind.Unknown);
        var outbox = new OcrDeliveryOutbox(pair.Job, pair.Events);
        var publisher = new OcrOutboxPublisher(streams, outbox, pair.Synthetic, OcrDeliveryPolicy(),
            NullLogger<OcrOutboxPublisher>.Instance, pair.Events);
        Assert.Equal(PublicationDisposition.Pending, (await publisher.PublishBatchAsync()).Disposition);
        Assert.Equal(3, streams.Bodies.Count);
        Assert.All(streams.Bodies, body => Assert.Equal(pair.Job.OutcomeBody, body));
        Assert.False(outbox.Confirmed);
    }

    [Fact]
    public async Task Ocr_background_publisher_resumes_after_exhausted_uncertain_publications_without_restart()
    {
        var pair = OcrDeliveryPair();
        var streams = new OcrDeliveryStreams();
        for (var i = 0; i < 3; i++) streams.Failures.Enqueue(TransportFailureKind.Unknown);
        var outbox = new OcrDeliveryOutbox(pair.Job, pair.Events);
        using var publisher = new OcrOutboxPublisher(streams, outbox, pair.Synthetic, OcrDeliveryPolicy(),
            NullLogger<OcrOutboxPublisher>.Instance, pair.Events);
        await publisher.StartAsync(CancellationToken.None);
        try
        {
            var completed = await Task.WhenAny(outbox.Published.Task, publisher.ExecuteTask!, Task.Delay(TimeSpan.FromSeconds(3)));
            Assert.Same(outbox.Published.Task, completed);
            Assert.True(outbox.Confirmed);
            Assert.Equal(4, streams.Bodies.Count);
            Assert.All(streams.Bodies, body => Assert.Equal(pair.Job.OutcomeBody, body));
        }
        finally { await publisher.StopAsync(CancellationToken.None); }
    }

    [Theory]
    [InlineData(StorageFailureKind.Unavailable)]
    [InlineData(StorageFailureKind.RetryableTransaction)]
    [InlineData(StorageFailureKind.OutcomeUnknown)]
    public async Task Ocr_background_publisher_resumes_after_transient_database_failure_without_restart(StorageFailureKind failure)
    {
        var pair = OcrDeliveryPair();
        var streams = new OcrDeliveryStreams();
        var outbox = new OcrDeliveryOutbox(pair.Job, pair.Events);
        outbox.ReadFailures.Enqueue(failure);
        using var publisher = new OcrOutboxPublisher(streams, outbox, pair.Synthetic, OcrDeliveryPolicy(),
            NullLogger<OcrOutboxPublisher>.Instance, pair.Events);
        await publisher.StartAsync(CancellationToken.None);
        try
        {
            var completed = await Task.WhenAny(outbox.Published.Task, publisher.ExecuteTask!, Task.Delay(TimeSpan.FromSeconds(3)));
            Assert.Same(outbox.Published.Task, completed);
            Assert.Equal(pair.Job.OutcomeBody, Assert.Single(streams.Bodies));
            Assert.True(outbox.Confirmed);
        }
        finally { await publisher.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task Ocr_outbox_lost_database_confirmation_republishes_original_after_reconstruction()
    {
        var pair = OcrDeliveryPair();
        var streams = new OcrDeliveryStreams();
        var outbox = new OcrDeliveryOutbox(pair.Job, pair.Events) { LoseConfirmation = true };
        OcrOutboxPublisher Publisher() => new(streams, outbox, pair.Synthetic, OcrDeliveryPolicy(),
            NullLogger<OcrOutboxPublisher>.Instance, pair.Events);
        await Assert.ThrowsAsync<OcrStorageException>(() => Publisher().PublishBatchAsync());
        Assert.False(outbox.Confirmed);
        Assert.Equal(PublicationDisposition.Published, (await Publisher().PublishBatchAsync()).Disposition);
        Assert.Equal(2, streams.Bodies.Count);
        Assert.All(streams.Bodies, body => Assert.Equal(pair.Job.OutcomeBody, body));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ocr_outbox_rejects_incorrect_event_or_job_metadata_before_publication(bool wrongJob)
    {
        var pair = OcrDeliveryPair();
        var streams = new OcrDeliveryStreams();
        var outbox = new OcrDeliveryOutbox(pair.Job, pair.Events) { WrongJob = wrongJob, WrongEvent = !wrongJob };
        var publisher = new OcrOutboxPublisher(streams, outbox, pair.Synthetic, OcrDeliveryPolicy(),
            NullLogger<OcrOutboxPublisher>.Instance, pair.Events);
        Assert.Equal("OUTBOX_BINDING", (await Assert.ThrowsAsync<ContractException>(() => publisher.PublishBatchAsync())).Code);
        Assert.Empty(streams.Bodies);
        Assert.False(outbox.Confirmed);
    }

    [Fact]
    public async Task Default_synthetic_publisher_and_replay_still_refuse_Ocr()
    {
        var pair = OcrDeliveryPair();
        var streams = new OcrDeliveryStreams();
        var outbox = new OcrDeliveryOutbox(pair.Job, pair.Events);
        var publisher = new OcrOutboxPublisher(streams, outbox, pair.Synthetic, OcrDeliveryPolicy(),
            NullLogger<OcrOutboxPublisher>.Instance);
        await Assert.ThrowsAsync<ContractException>(() => publisher.PublishBatchAsync());
        var replay = new StoredOutcomeReplay(new OcrReadOnlyJobs(pair.Job), streams, pair.Synthetic, OcrDeliveryPolicy(), _ => { });
        await Assert.ThrowsAsync<ContractException>(() => replay.ReplayAsync(pair.Job.Key, Guid.NewGuid()));
        Assert.Empty(streams.Bodies);
    }

    private sealed class OcrReadOnlyJobs(JobSnapshot job) : IJobStore
    {
        public Task<JobSnapshot?> ReadAsync(JobKey key, CancellationToken cancellationToken = default) => Task.FromResult<JobSnapshot?>(job);
        public Task<AdmissionResult> AdmitAsync(string body, CancellationToken cancellationToken = default) => throw new InvalidOperationException();
        public Task<ExecutionLease?> TryAcquireAsync(JobKey key, string owner, CancellationToken cancellationToken = default) => throw new InvalidOperationException();
        public Task<ExecutionLease?> RenewAsync(ExecutionLease lease, CancellationToken cancellationToken = default) => throw new InvalidOperationException();
        public Task<CompletionDisposition> CompleteAsync(ExecutionLease lease, string body, CancellationToken cancellationToken = default) => throw new InvalidOperationException();
    }

    private sealed class OcrDeliveryStreams : IEventStreams
    {
        public List<string> Bodies { get; } = [];
        public List<string> Calls { get; init; } = [];
        public Queue<TransportFailureKind> Failures { get; } = new();
        public Task<string> PublishOutcomeAsync(string body, CancellationToken cancellationToken)
        {
            Calls.Add("publish"); Bodies.Add(body);
            return Failures.TryDequeue(out var failure) ? Task.FromException<string>(new OcrTransportException(failure)) : Task.FromResult("1-0");
        }
        public Task<IReadOnlyList<StreamDelivery>> ReadRequestsAsync(CancellationToken cancellationToken) => throw new InvalidOperationException();
        public Task AcknowledgeAsync(string id, CancellationToken cancellationToken) => throw new InvalidOperationException();
        public Task QuarantineAsync(StreamDelivery delivery, string? id, string reason, CancellationToken cancellationToken) => throw new InvalidOperationException();
    }

    private sealed class OcrDeliveryOutbox(JobSnapshot job, IJobEventContracts events) : IOutbox
    {
        public bool Confirmed;
        public bool LoseConfirmation;
        public bool WrongJob;
        public bool WrongEvent;
        public TaskCompletionSource Published { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Queue<StorageFailureKind> ReadFailures { get; } = new();
        public List<string> Calls { get; init; } = [];
        public Task<IReadOnlyList<PendingOutcome>> ReadPendingAsync(int limit, CancellationToken cancellationToken = default)
        {
            if (ReadFailures.TryDequeue(out var failure)) throw new OcrStorageException(failure);
            return Task.FromResult<IReadOnlyList<PendingOutcome>>(Confirmed ? [] : [new(WrongJob ? new(Guid.NewGuid(), 1) : job.Key,
                WrongEvent ? Guid.NewGuid() : events.ReadOutcome(job.OutcomeBody!).EventId, job.OutcomeBody!)]);
        }
        public Task<bool> ConfirmPublishedAsync(Guid eventId, CancellationToken cancellationToken = default)
        {
            Calls.Add("confirm");
            if (LoseConfirmation)
            {
                LoseConfirmation = false;
                throw new OcrStorageException(StorageFailureKind.OutcomeUnknown);
            }
            Confirmed = true;
            Published.TrySetResult();
            return Task.FromResult(true);
        }
    }
}
