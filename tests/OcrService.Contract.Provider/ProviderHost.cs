using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using OcrService.Application.Engines;

namespace OcrService.Contract.Provider;

// Runs the real OcrService.Api on Kestrel (Pact replays real HTTP) and replaces
// only the OCR processor, so each provider state decides the outcome.
internal sealed class ProviderHost : WebApplicationFactory<Program>
{
    private readonly ScenarioOcrProcessor _processor = new();

    public IReadOnlyCollection<string> MimeMismatches => _processor.MimeMismatches;

    protected override void ConfigureWebHost(IWebHostBuilder builder) =>
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IOcrProcessor>(_processor);
            services.AddSingleton<IStartupFilter>(new ProviderStateStartupFilter(_processor));
        });

    public Uri StartAndGetAddress()
    {
        UseKestrel(0);
        StartServer();
        var addresses = Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
        return new Uri(addresses.First());
    }
}

// Handles Pact's provider-state callback before the API pipeline.
internal sealed class ProviderStateStartupFilter(ScenarioOcrProcessor processor) : IStartupFilter
{
    public const string Path = "/provider-states";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Map(Path, branch => branch.Run(async context =>
        {
            using var body = await JsonDocument.ParseAsync(context.Request.Body);
            processor.Use(body.RootElement.GetProperty("state").GetString());
            context.Response.StatusCode = StatusCodes.Status200OK;
        }));
        next(app);
    };
}

// Maps each provider state to the outcome the contract promises.
internal sealed class ScenarioOcrProcessor : IOcrProcessor
{
    private static readonly byte[] Archive = "%PDF-1.7 provider-archive"u8.ToArray();

    // Must match the options in the pact interaction OCR-25.
    private static readonly OcrOptions ExpectedOptions = new(
        OcrMode.Redo, Pages: 2, ProduceArchive: true, ImageDpi: 72, Rotate: true,
        Deskew: false, Clean: OcrClean.CleanFinal, MaxImagePixels: 89478485.0);
    private string? _state;
    private readonly ConcurrentQueue<string> _mimeMismatches = new();

    public IReadOnlyCollection<string> MimeMismatches => _mimeMismatches.ToArray();

    public void Use(string? state) => _state = state;

    public Task<OcrResult> ProcessAsync(byte[] input, string mimeType, OcrOptions? options = null)
    {
        // Each scenario has the MIME type used by its Pact request.
        var expectedMimeType = _state switch
        {
            "a digitally signed PDF is submitted" or
            "a scanned three-page PDF is submitted with options" or
            "a scanned three-page PDF is submitted" => "application/pdf",
            "a PNG image containing text is submitted" or
            "a PNG image without text is submitted" or
            "a corrupt PNG image is submitted" or
            "the OCR engine fails on a valid image" => "image/png",
            "a plain text document is submitted" => "text/plain",
            _ => null,
        };

        if (expectedMimeType is not null && mimeType != expectedMimeType)
        {
            var message = $"State '{_state}': expected MIME type '{expectedMimeType}', received '{mimeType}'.";
            _mimeMismatches.Enqueue(message);
            return Task.FromException<OcrResult>(new ProviderMimeMismatchException(message));
        }

        return _state switch
        {
            "a digitally signed PDF is submitted" =>
                Task.FromResult(new OcrResult("This is a digitally signed PDF", null)),
            "a scanned three-page PDF is submitted with options" => options == ExpectedOptions
                ? Task.FromResult(new OcrResult("page 1\npage 2", Archive))
                : Task.FromException<OcrResult>(new InvalidOperationException(
                    $"The API did not pass the requested options to the processor: {options}")),
            "a plain text document is submitted" =>
                Task.FromException<OcrResult>(new OcrUnsupportedMediaTypeException("Unsupported media type: text/plain.")),
            "a PNG image containing text is submitted" =>
                Task.FromResult(new OcrResult("This is a test document.", Archive)),
            "a scanned three-page PDF is submitted" =>
                Task.FromResult(new OcrResult("page 1\npage 2\npage 3", Archive)),
            "a PNG image without text is submitted" =>
                Task.FromResult(new OcrResult(string.Empty, Archive)),
            "a corrupt PNG image is submitted" =>
                Task.FromException<OcrResult>(new OcrInvalidInputException("The image could not be decoded.")),
            "the OCR engine fails on a valid image" =>
                Task.FromException<OcrResult>(new InvalidOperationException("OCR engine failed")),
            _ => throw new InvalidOperationException($"Unknown provider state: '{_state}'."),
        };
    }
}

internal sealed class ProviderMimeMismatchException(string message) : Exception(message);
