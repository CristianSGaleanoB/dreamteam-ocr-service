using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OcrService.Application.Configuration;
using OcrService.Application.Jobs;
using OcrService.Application.Messaging;
using OcrService.Infrastructure.Contracts;
using OcrService.Infrastructure.Messaging;

var builder = Host.CreateApplicationBuilder();
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole();
builder.Services.AddSingleton(_ => CanonicalCatalog.LoadEventContracts(
    builder.Configuration["Synthetic:Catalog"] ?? throw new ArgumentException("Pinned catalog required.")));
builder.Services.AddOcrMessaging(builder.Configuration);
using var host = builder.Build();
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
try
{
    if (host.Services.GetService<IJobStore>() is null)
    { Console.WriteLine("OCR_SYNTHETIC_DISABLED"); return 0; }
    _ = host.Services.GetRequiredService<IOptions<BrokerOptions>>().Value;
    var policy = host.Services.GetRequiredService<IOptions<DeliveryOptions>>().Value;
    _ = host.Services.GetRequiredService<IOptions<DatabaseOptions>>().Value;
    if (!host.Services.GetRequiredService<IServiceProviderIsService>().IsService(typeof(SyntheticOcrRequestWorker)))
        throw new ArgumentException("Synthetic messaging composition required.");
    if (args.Length == 4 && args[0] == "replay")
    {
        var key = new JobKey(Guid.Parse(args[1]), long.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture));
        var operation = Guid.Parse(args[3]);
        var logger = host.Services.GetRequiredService<ILogger<StoredOutcomeReplay>>();
        var replay = new StoredOutcomeReplay(host.Services.GetRequiredService<IJobStore>(),
            host.Services.GetRequiredService<IEventStreams>(), host.Services.GetRequiredService<PaperlessAcl.Contracts.EventContracts>(),
            policy, entry => logger.LogInformation("Synthetic replay {OperationId} request {RequestId} generation {Generation} send {Send} disposition {Disposition}",
                entry.OperationId, entry.Job.RequestId, entry.Job.Generation, entry.Send, entry.Disposition));
        var result = await replay.ReplayAsync(key, operation, cancellation.Token);
        Console.WriteLine("OCR_REPLAY_" + result.ToString().ToUpperInvariant());
        return result == ReplayDisposition.Published ? 0 : 2;
    }
    if (args.Length == 1 && args[0] == "step")
    {
        await host.Services.GetRequiredService<SyntheticOcrRequestWorker>().RunOnceAsync(cancellation.Token);
        var result = await host.Services.GetRequiredService<OcrOutboxPublisher>().PublishBatchAsync(cancellation.Token);
        return result.Disposition == PublicationDisposition.Published ? 0 : 2;
    }
    if (args.Length != 1 || args[0] != "run") throw new ArgumentException("Use run, step, or replay with request/generation/operation identifiers.");
    await host.RunAsync(cancellation.Token);
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine("OCR_SYNTHETIC_STOPPED_" + error.GetType().Name);
    return 1;
}
