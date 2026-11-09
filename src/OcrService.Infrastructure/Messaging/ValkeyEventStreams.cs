using System.Text;
using OcrService.Application.Configuration;
using OcrService.Application.Messaging;
using OcrService.Infrastructure.Trust;
using PaperlessAcl.Contracts;
using StackExchange.Redis;

namespace OcrService.Infrastructure.Messaging;

public sealed class ValkeyEventStreams : IEventStreams
{
    private readonly IDatabase? database;
    private readonly ValkeyConnection? connection;
    private readonly BrokerOptions options;
    private readonly EventSigner? signer;
    private readonly TimeProvider clock;
    private RedisValue cursor = "0-0";

    /// <summary>With a <paramref name="signer"/>, every published outcome (including stored-outcome replay)
    /// carries a G3 sidecar in a separate <c>trust</c> field; the envelope bytes are unchanged.</summary>
    public ValkeyEventStreams(IDatabase database, BrokerOptions options, EventSigner? signer = null, TimeProvider? clock = null)
    { this.database = database; this.options = options; this.signer = signer; this.clock = clock ?? TimeProvider.System; }
    public ValkeyEventStreams(ValkeyConnection connection, BrokerOptions options, EventSigner? signer = null, TimeProvider? clock = null)
    { this.connection = connection; this.options = options; this.signer = signer; this.clock = clock ?? TimeProvider.System; }
    private async Task<IDatabase> Database(CancellationToken ct) => database ?? (await connection!.GetAsync(ct)).GetDatabase();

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

    public Task AcknowledgeAsync(string entryId, CancellationToken cancellationToken) => Invoke(async ct =>
    {
        _ = await (await Database(ct)).StreamAcknowledgeAsync(options.RequestStream, options.RequestGroup, entryId).WaitAsync(ct);
        return true;
    }, cancellationToken);

    public Task<string> PublishOutcomeAsync(string body, CancellationToken cancellationToken)
    {
        if (Encoding.UTF8.GetByteCount(body) > OcrProtocol.MaximumEventBytes) throw new ContractException("EVENT_TOO_LARGE");
        NameValueEntry[] fields = signer is null ? [new("envelope", body)] : [new("envelope", body), new("trust", Sign(body))];
        return Invoke(async ct => (await (await Database(ct)).StreamAddAsync(options.OutcomeStream, fields).WaitAsync(ct)).ToString(), cancellationToken);
    }

    /// <summary>Accepts exactly <c>envelope</c> or <c>envelope</c> + <c>trust</c>; anything else is malformed (empty body).</summary>
    private static (string Body, string? Trust) Fields(NameValueEntry[] values)
    {
        var envelope = values.Where(v => v.Name == "envelope").ToArray();
        var trust = values.Where(v => v.Name == "trust").ToArray();
        if (envelope.Length != 1 || trust.Length > 1 || values.Length != envelope.Length + trust.Length) return ("", null);
        return (envelope[0].Value.ToString(), trust.Length == 1 ? trust[0].Value.ToString() : null);
    }

    private string Sign(string body)
    {
        using var document = System.Text.Json.JsonDocument.Parse(body);
        var e = document.RootElement;
        return signer!.Sign(body, e.GetProperty("event_type").GetString()!, e.GetProperty("event_id").GetString()!,
            e.GetProperty("request_id").GetString()!, e.GetProperty("producer").GetString()!, TrustParties.Acl,
            clock.GetUtcNow(), null);
    }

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
