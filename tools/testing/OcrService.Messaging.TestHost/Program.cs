using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OcrService.Application.Messaging;
using OcrService.Infrastructure.Messaging;
using PaperlessAcl.Contracts;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSingleton(new EventContracts(Environment.GetEnvironmentVariable("SVC5_TEST_CATALOG")
    ?? throw new InvalidOperationException("Synthetic test catalog required.")));
builder.Services.AddOcrMessaging(builder.Configuration);
builder.Services.AddSingleton<ISyntheticJobProcessor, InterruptedProcessor>();
using var host = builder.Build();
await host.RunAsync();

sealed class InterruptedProcessor : ISyntheticJobProcessor
{
    public async Task<OcrEvent> ProcessAsync(OcrEvent request, CancellationToken cancellationToken)
    {
        Console.WriteLine("SVC5_EXECUTION_STARTED");
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        throw new InvalidOperationException("Unreachable synthetic test path.");
    }
}
