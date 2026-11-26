using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OcrService.Application.Configuration;
using OcrService.Application.Jobs;
using OcrService.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddOcrDatabaseOptions(builder.Configuration);
using var host = builder.Build();
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; cancellation.Cancel(); };
try
{
    var options = host.Services.GetRequiredService<IOptions<DatabaseOptions>>().Value;
    if (builder.Configuration["Ocr:Provider"] == "azure-document-intelligence")
    {
        var storage = builder.Configuration.GetSection(CheckpointStorageOptions.SectionName).Get<CheckpointStorageOptions>()
            ?? throw new ArgumentException("Checkpoint capacity is required.");
        await PostgresMigrations.ApplyProviderExecutionAsync(options, storage, cancellation.Token);
    }
    else await PostgresMigrations.ApplyAsync(options, cancellation.Token);
    Console.WriteLine("OCR schema migration completed.");
    return 0;
}
catch (Exception error) when (error is OcrStorageException or ArgumentException or
    OptionsValidationException or InvalidDataException or OperationCanceledException)
{
    Console.Error.WriteLine("OCR schema migration failed; no runtime admission authorized.");
    return 1;
}
