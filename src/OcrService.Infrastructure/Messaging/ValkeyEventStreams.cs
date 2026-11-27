using System.Text;
using OcrService.Application.Configuration;
using OcrService.Application.Messaging;
using OcrService.Infrastructure.Trust;
using PaperlessAcl.Contracts;
using StackExchange.Redis;

namespace OcrService.Infrastructure.Messaging;

/// <summary>Implements bounded service-side Streams consumption, signed outcome append and payload-free quarantine.</summary>
public sealed class ValkeyEventStreams : IEventStreams
{
    /// <summary>Optional preconnected database adapter for isolated composition.</summary>
    private readonly IDatabase? database;
    /// <summary>Lazy owned broker connection used when no preconnected database is supplied.</summary>
    private readonly ValkeyConnection? connection;
    /// <summary>Exact stream/group identities and finite command/reclaim bounds.</summary>
    private readonly BrokerOptions options;
    /// <summary>Optional detached-signature producer for outcome publication.</summary>
    private readonly EventSigner? signer;
    /// <summary>Clock supplying signing timestamps without changing envelope identity.</summary>
    private readonly TimeProvider clock;
    /// <summary>XAUTOCLAIM scan hint; durable correctness remains in jobs and pending entries.</summary>
    private RedisValue cursor = "0-0";

    /// <summary>With a <paramref name="signer"/>, every published outcome (including stored-outcome replay)
    /// carries a G3 sidecar in a separate <c>trust</c> field; the envelope bytes are unchanged.</summary>
    /// <param name="database">Configured Valkey database used by this transport.</param>
    /// <param name="options">Configured request/outcome streams, consumer group and finite broker limits.</param>
    /// <param name="signer">Optional detached outcome signer.</param>
    /// <param name="clock">Optional clock for signing and admission/handle timing.</param>
    public ValkeyEventStreams(IDatabase database, BrokerOptions options, EventSigner? signer = null, TimeProvider? clock = null)
    { this.database = database; this.options = options; this.signer = signer; this.clock = clock ?? TimeProvider.System; }
    /// <summary>Binds Streams operations to the selected connection and optional outcome signer.</summary>
    /// <param name="connection">Shared configured Valkey connection owner.</param>
    /// <param name="options">Configured request/outcome streams, consumer group and finite broker limits.</param>
    /// <param name="signer">Optional detached outcome signer.</param>
    /// <param name="clock">Optional clock for signing and admission/handle timing.</param>
    public ValkeyEventStreams(ValkeyConnection connection, BrokerOptions options, EventSigner? signer = null, TimeProvider? clock = null)
    { this.connection = connection; this.options = options; this.signer = signer; this.clock = clock ?? TimeProvider.System; }
    /// <summary>Returns the preconnected database or acquires the shared TLS multiplexer.</summary>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the configured broker database from the supplied or shared connection.</returns>
    private async Task<IDatabase> Database(CancellationToken ct) => database ?? (await connection!.GetAsync(ct)).GetDatabase();

    /// <summary>Reclaims idle pending entries before reading new group entries and attaches observed delivery counts.</summary>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding bounded request/integration deliveries with their broker identities.</returns>
    public Task<IReadOnlyList<StreamDelivery>> ReadRequestsAsync(CancellationToken cancellationToken) =>
        Invoke<IReadOnlyList<StreamDelivery>>(async ct =>
        {
            var db = await Database(ct);
            try { await db.StreamCreateConsumerGroupAsync(options.RequestStream, options.RequestGroup, "0-0", true).WaitAsync(ct); }
            catch (RedisServerException error) when (error.Message.StartsWith("BUSYGROUP", StringComparison.Ordinal)) { }
            var reclaimed = await db.StreamAutoClaimAsync(options.RequestStream, options.RequestGroup, options.ConsumerName,
                options.ReclaimAfterMilliseconds, cursor, options.BatchSize).WaitAsync(ct);
            cursor = reclaimed.NextStartId;
            var entries = reclaimed.ClaimedEntries.Length > 0 ? reclaimed.ClaimedEntries :
                await db.StreamReadGroupAsync(options.RequestStream, options.RequestGroup, options.ConsumerName, ">", options.BatchSize).WaitAsync(ct);
            var result = new List<StreamDelivery>(entries.Length);
            foreach (var entry in entries)
            {
                var pending = await db.StreamPendingMessagesAsync(options.RequestStream, options.RequestGroup, 1,
                    RedisValue.Null, entry.Id, entry.Id).WaitAsync(ct);
                var (body, trust) = Fields(entry.Values);
                result.Add(new(entry.Id.ToString(), body, pending.Length == 1 ? pending[0].DeliveryCount : 0, trust));
            }
            return result;
        }, cancellationToken);

    /// <summary>Acknowledges the exact request entry in the configured consumer group.</summary>
    /// <param name="entryId">Exact broker entry identity to acknowledge.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    public Task AcknowledgeAsync(string entryId, CancellationToken cancellationToken) => Invoke(async ct =>
    {
        _ = await (await Database(ct)).StreamAcknowledgeAsync(options.RequestStream, options.RequestGroup, entryId).WaitAsync(ct);
        return true;
    }, cancellationToken);

    /// <summary>Bounds envelope size and appends it with an optional detached trust sidecar.</summary>
    /// <param name="body">Serialized event envelope to validate or retain.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the broker entry identity from a confirmed append; failures may leave publication uncertain.</returns>
    public Task<string> PublishOutcomeAsync(string body, CancellationToken cancellationToken)
    {
        if (Encoding.UTF8.GetByteCount(body) > OcrProtocol.MaximumEventBytes) throw new ContractException("EVENT_TOO_LARGE");
        NameValueEntry[] fields = signer is null ? [new("envelope", body)] : [new("envelope", body), new("trust", Sign(body))];
        return Invoke(async ct => (await (await Database(ct)).StreamAddAsync(options.OutcomeStream, fields).WaitAsync(ct)).ToString(), cancellationToken);
    }

    /// <summary>Accepts exactly <c>envelope</c> or <c>envelope</c> + <c>trust</c>; anything else is malformed (empty body).</summary>
    /// <param name="values">Broker fields to validate as exactly envelope and optional trust.</param>
    /// <returns>The envelope and optional detached signature, or an empty body for malformed fields.</returns>
    private static (string Body, string? Trust) Fields(NameValueEntry[] values)
    {
        var envelope = values.Where(v => v.Name == "envelope").ToArray();
        var trust = values.Where(v => v.Name == "trust").ToArray();
        if (envelope.Length != 1 || trust.Length > 1 || values.Length != envelope.Length + trust.Length) return ("", null);
        return (envelope[0].Value.ToString(), trust.Length == 1 ? trust[0].Value.ToString() : null);
    }

    /// <summary>Signs the immutable outcome identity for the ACL consumer without changing its envelope bytes.</summary>
    /// <param name="body">Serialized event envelope to validate or retain.</param>
    /// <returns>A detached ES256 trust sidecar; the envelope bytes remain unchanged.</returns>
    private string Sign(string body)
    {
        using var document = System.Text.Json.JsonDocument.Parse(body);
        var e = document.RootElement;
        return signer!.Sign(body, e.GetProperty("event_type").GetString()!, e.GetProperty("event_id").GetString()!,
            e.GetProperty("request_id").GetString()!, e.GetProperty("producer").GetString()!, TrustParties.Acl,
            clock.GetUtcNow(), null);
    }

    /// <summary>Appends only bounded safe rejection metadata, never the rejected event body.</summary>
    /// <param name="delivery">Observed stream delivery to consume or quarantine.</param>
    /// <param name="eventId">Stable event identity used for confirmation or quarantine.</param>
    /// <param name="reason">Safe rejection code without event content.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    public Task QuarantineAsync(StreamDelivery delivery, string? eventId, string reason, CancellationToken cancellationToken) =>
        Invoke(async ct =>
        {
            if (reason.Length is < 1 or > 80 || reason.Any(c => !char.IsAsciiLetterUpper(c) && c != '_'))
                throw new ArgumentException("Invalid quarantine reason.");
            NameValueEntry[] metadata = [new("source_id", delivery.Id), new("event_id", eventId ?? ""),
                new("reason", reason), new("delivery_count", delivery.DeliveryCount)];
            await (await Database(ct)).StreamAddAsync(options.DeadLetterStream, metadata).WaitAsync(ct);
            return true;
        }, cancellationToken);

    /// <summary>Bounds a broker operation and classifies timeout/cancellation uncertainty separately from explicit server rejection.</summary>
    /// <param name="action">Broker operation invoked with cancellation and mapped to safe transport failure knowledge.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <typeparam name="T">Result type returned by the owned boundary.</typeparam>
    /// <returns>A task yielding the value returned by the operation executed inside this owned boundary.</returns>
    private async Task<T> Invoke<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(options.OperationTimeoutMilliseconds);
        try { return await action(deadline.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new OcrTransportException(TransportFailureKind.Unknown); }
        catch (RedisServerException) { throw new OcrTransportException(TransportFailureKind.Rejected); }
        catch (RedisConnectionException) { throw new OcrTransportException(TransportFailureKind.Unavailable); }
        catch (Exception error) when (error is RedisTimeoutException or TimeoutException)
        { throw new OcrTransportException(TransportFailureKind.Unknown); }
    }
}
