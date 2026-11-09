using System.Text.Json;
using OcrService.Application;
using OcrService.Application.Configuration;
using OcrService.Application.Jobs;
using OcrService.Application.Messaging;
using PaperlessAcl.Contracts;

namespace OcrService.Application.Tests;

public sealed class StoredOutcomeReplayTests
{
    private readonly EventContracts contracts = new(Path.Combine(AppContext.BaseDirectory, "catalog"));
    private readonly DeliveryOptions policy = new()
    { MaximumPublicationAttempts = 3, MaximumDeliveryCount = 3, PublicationBackoffMilliseconds = 10 };

    private async Task<(JobKey Key, JobSnapshot Snapshot)> Completed()
    {
        using var vectors = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "catalog/vectors/events.v1.json")));
        var request = contracts.Read(vectors.RootElement[0].GetProperty("instance").GetRawText());
        var outcome = await new TransportTestProcessor(contracts, true).ProcessAsync(request, CancellationToken.None);
        var key = new JobKey(Guid.Parse(request.RequestId), request.AttemptGeneration);
        return (key, new(key, contracts.Write(request), JobState.Completed, 2, null, contracts.Write(outcome)));
    }

    [Fact]
    public async Task PublishesExactStoredBytesWithoutExecutingOrMutatingJob()
    {
        var (key, snapshot) = await Completed();
        var jobs = new Jobs(snapshot);
        var streams = new Streams();
        var audit = new List<ReplayAudit>();
        var operation = Guid.NewGuid();
        var replay = new StoredOutcomeReplay(jobs, streams, contracts, policy, audit.Add);
        Assert.Equal(ReplayDisposition.Published, await replay.ReplayAsync(key, operation));
        Assert.Equal(new[] { snapshot.OutcomeBody }, streams.Bodies);
        Assert.Equal(1, jobs.Reads);
        Assert.All(audit, entry => Assert.Equal(operation, entry.OperationId));
        Assert.Equal(ReplayDisposition.Published, audit[^1].Disposition);
    }

    [Theory]
    [InlineData(TransportFailureKind.Unknown)]
    [InlineData(TransportFailureKind.Unavailable)]
    public async Task UnconfirmedSendsUseFiniteBudgetAndSameIdentity(TransportFailureKind failure)
    {
        var (key, snapshot) = await Completed();
        var streams = new Streams { Failure = failure };
        var replay = new StoredOutcomeReplay(new Jobs(snapshot), streams, contracts, policy, _ => { });
        Assert.Equal(ReplayDisposition.Pending, await replay.ReplayAsync(key, Guid.NewGuid()));
        Assert.Equal(3, streams.Bodies.Count);
        Assert.All(streams.Bodies, body => Assert.Equal(snapshot.OutcomeBody, body));
    }

    [Fact]
    public async Task DefinitiveRejectionStopsWithoutRetry()
    {
        var (key, snapshot) = await Completed();
        var streams = new Streams { Failure = TransportFailureKind.Rejected };
        var replay = new StoredOutcomeReplay(new Jobs(snapshot), streams, contracts, policy, _ => { });
        Assert.Equal(ReplayDisposition.Rejected, await replay.ReplayAsync(key, Guid.NewGuid()));
        Assert.Single(streams.Bodies);
    }

    [Fact]
    public async Task RejectionAfterLostConfirmationRetainsUncertainty()
    {
        var (key, snapshot) = await Completed();
        var streams = new Streams();
        streams.Failures.Enqueue(TransportFailureKind.Unknown);
        streams.Failures.Enqueue(TransportFailureKind.Rejected);
        var replay = new StoredOutcomeReplay(new Jobs(snapshot), streams, contracts, policy, _ => { });
        Assert.Equal(ReplayDisposition.Pending, await replay.ReplayAsync(key, Guid.NewGuid()));
        Assert.Equal(2, streams.Bodies.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrIncompleteJobDoesNotPublish(bool missing)
    {
        var (key, snapshot) = await Completed();
        var streams = new Streams();
        var jobs = new Jobs(missing ? null : snapshot with { State = JobState.Pending, OutcomeBody = null });
        var replay = new StoredOutcomeReplay(jobs, streams, contracts, policy, _ => { });
        Assert.Equal(ReplayDisposition.NotTerminal, await replay.ReplayAsync(key, Guid.NewGuid()));
        Assert.Empty(streams.Bodies);
    }

    [Fact]
    public async Task MismatchedOutcomeNeverPublishes()
    {
        var (key, snapshot) = await Completed();
        var outcome = contracts.Read(snapshot.OutcomeBody!);
        var streams = new Streams();
        var jobs = new Jobs(snapshot with { OutcomeBody = contracts.Write(outcome with { CorrelationId = Guid.NewGuid().ToString() }) });
        var replay = new StoredOutcomeReplay(jobs, streams, contracts, policy, _ => { });
        await Assert.ThrowsAsync<ContractException>(() => replay.ReplayAsync(key, Guid.NewGuid()));
        Assert.Empty(streams.Bodies);
    }

    [Fact]
    public async Task CancellationStopsBeforeStorageOrPublication()
    {
        var jobs = new Jobs(null);
        var streams = new Streams();
        var replay = new StoredOutcomeReplay(jobs, streams, contracts, policy, _ => { });
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => replay.ReplayAsync(new(Guid.NewGuid(), 1), Guid.NewGuid(), cancellation.Token));
        Assert.Equal(0, jobs.Reads);
        Assert.Empty(streams.Bodies);
    }

    private sealed class Jobs(JobSnapshot? snapshot) : IJobStore
    {
        public int Reads { get; private set; }
        public Task<JobSnapshot?> ReadAsync(JobKey key, CancellationToken cancellationToken = default)
        { Reads++; return Task.FromResult(snapshot); }
        public Task<AdmissionResult> AdmitAsync(string body, CancellationToken cancellationToken = default) => throw new InvalidOperationException();
        public Task<ExecutionLease?> TryAcquireAsync(JobKey key, string owner, CancellationToken cancellationToken = default) => throw new InvalidOperationException();
        public Task<ExecutionLease?> RenewAsync(ExecutionLease lease, CancellationToken cancellationToken = default) => throw new InvalidOperationException();
        public Task<CompletionDisposition> CompleteAsync(ExecutionLease lease, string body, CancellationToken cancellationToken = default) => throw new InvalidOperationException();
    }

    private sealed class Streams : IEventStreams
    {
        public List<string> Bodies { get; } = [];
        public Queue<TransportFailureKind> Failures { get; } = new();
        public TransportFailureKind? Failure { get; init; }
        public Task<string> PublishOutcomeAsync(string body, CancellationToken cancellationToken)
        {
            Bodies.Add(body);
            var failure = Failures.Count > 0 ? Failures.Dequeue() : Failure;
            return failure is { } kind ? Task.FromException<string>(new OcrTransportException(kind)) : Task.FromResult("1-0");
        }
        public Task<IReadOnlyList<StreamDelivery>> ReadRequestsAsync(CancellationToken cancellationToken) => throw new InvalidOperationException();
        public Task AcknowledgeAsync(string id, CancellationToken cancellationToken) => throw new InvalidOperationException();
        public Task QuarantineAsync(StreamDelivery delivery, string? id, string reason, CancellationToken cancellationToken) => throw new InvalidOperationException();
    }
}
