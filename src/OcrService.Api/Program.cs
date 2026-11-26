using Microsoft.Extensions.DependencyInjection.Extensions;
using OcrService.Application.Jobs;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using OcrService.Api;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;
using OcrService.Infrastructure.Artifacts;
using OcrService.Infrastructure.Contracts;
using OcrService.Infrastructure.Diagnostics;
using OcrService.Infrastructure.Engines;
using OcrService.Infrastructure.Messaging;
using PaperlessAcl.Contracts;
using OcrService.Infrastructure.Providers;
using OcrService.Infrastructure.Engines.AzureDocumentIntelligence;

if (args.Length == 1 && args[0] is "--probe-liveness" or "--probe-readiness")
{
    using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
    try
    {
        using var response = await client.GetAsync("http://127.0.0.1:8080/health" + (args[0] == "--probe-readiness" ? "/ready" : ""));
        Environment.ExitCode = response.IsSuccessStatusCode ? 0 : 1;
    }
    catch (HttpRequestException) { Environment.ExitCode = 1; }
    catch (OperationCanceledException) { Environment.ExitCode = 1; }
    return;
}

var builder = WebApplication.CreateBuilder(args);
if (builder.Configuration["cloud-manifest-output"] is { } manifestOutput)
{
    var documents = builder.Configuration.GetSection(DocumentProcessingOptions.SectionName).Get<DocumentProcessingOptions>() ?? new();
    var azure = builder.Configuration.GetSection(AzureDocumentIntelligenceOptions.SectionName).Get<AzureDocumentIntelligenceOptions>() ?? new();
    var execution = builder.Configuration.GetSection(CloudExecutionOptions.SectionName).Get<CloudExecutionOptions>() ?? new();
    if (!documents.IsRuntimeValid() || !azure.IsValid() || !execution.IsValid()) throw new InvalidDataException("Cloud measurement configuration is invalid.");
    CanonicalCatalog.Verify(documents.ContractsRoot);
    var bytes = CloudManifest.Measure(azure, documents, execution);
    await using var output = new FileStream(manifestOutput, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    await output.WriteAsync(bytes);
    Console.WriteLine("Cloud manifest measured; no provider request or credential read performed.");
    return;
}

builder.Logging.AddJsonConsole();
builder.Services.AddHealthChecks();
builder.Services.AddOpenApi();
builder.Services.AddCloudProvider(builder.Configuration);
if (!ProviderServices.IsCloud(builder.Configuration))
{
builder.Services.AddOptions<EngineOptions>()
    .BindConfiguration("Engine")
    .PostConfigure(options =>
    {
        options.ContractsRoot = Path.GetFullPath(options.ContractsRoot, builder.Environment.ContentRootPath);
        options.ManifestPath = Path.GetFullPath(options.ManifestPath, builder.Environment.ContentRootPath);
    })
    .Validate(options =>
    {
        if (!OcrMyPdfEngine.ValidateConfiguration(options) || !MultiformatEngine.ValidateConfiguration(options)) return false;
        try { CanonicalCatalog.Verify(options.ContractsRoot); return true; }
        catch (InvalidDataException) { return false; }
    }, "Engine configuration, runtime files or pinned manifests are invalid.")
    .ValidateOnStart();
builder.Services.AddSingleton<EventContracts>(provider =>
    CanonicalCatalog.LoadEventContracts(provider.GetRequiredService<IOptions<EngineOptions>>().Value.ContractsRoot));
    builder.Services.TryAddSingleton<G5Contracts>(provider =>
    {
        var options = provider.GetRequiredService<IOptions<EngineOptions>>().Value;

        return new G5Contracts(
            CanonicalCatalog.Verify(options.ContractsRoot),
            options.ManifestSha256,
            options.MultiformatEnabled ? options.MultiformatManifestSha256 : null);
    });

    builder.Services.TryAddSingleton<G5JobEventContracts>();
builder.Services.AddSingleton(provider => new EngineProcessRunner(provider.GetRequiredService<IOptions<EngineOptions>>().Value));
builder.Services.AddSingleton<IOcrEngine>(provider =>
{
    var options = provider.GetRequiredService<IOptions<EngineOptions>>().Value;
    var engine = new OcrMyPdfEngine(options, provider.GetRequiredService<EngineProcessRunner>());
    if (!options.MultiformatEnabled) return engine;
    return new MultiformatEngine(engine, options, new DocumentDependencies(
        provider.GetRequiredService<IHttpClientFactory>().CreateClient("ocr-tika"),
        provider.GetRequiredService<IHttpClientFactory>().CreateClient("ocr-gotenberg")));
});
foreach (var auxiliary in new[] { "tika", "gotenberg" })
{
    builder.Services.AddHttpClient("ocr-" + auxiliary, (provider, client) =>
    {
        var options = provider.GetRequiredService<IOptions<EngineOptions>>().Value;
        var endpoint = auxiliary == "tika" ? options.TikaEndpoint : options.GotenbergEndpoint;
        if (options.MultiformatEnabled) client.BaseAddress = new Uri(endpoint.TrimEnd('/') + "/");
        client.Timeout = Timeout.InfiniteTimeSpan;
    }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false
    });
}
builder.Services.AddSingleton<IOcrProcessor>(provider => new OcrProcessor(
    provider.GetRequiredService<IOcrEngine>(),
    provider.GetRequiredService<EventContracts>(),
    provider.GetRequiredService<IOptions<EngineOptions>>().Value));
}
builder.Services.AddOcrMessaging(builder.Configuration);
builder.Services.AddOcrArtifacts(builder.Configuration);
var diagnostics = builder.Services.AddOcrDiagnostics(builder.Configuration);

var app = builder.Build();

// Run the ValidateOnStart validators before Run: invalid configuration then fails before the host
// starts or is disposed, instead of racing host disposal during a failed start.
app.Services.GetService<IStartupValidator>()?.Validate();

if (diagnostics)
{
    app.UseAuthentication();
    app.UseAuthorization();
}

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

// Liveness stays dependency-free; readiness probes only registered dependencies. Both are anonymous
// and return status text only, never job data.
app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains(ReadinessChecks.Tag) })
    .AllowAnonymous();
if (diagnostics) app.MapOcrDiagnostics();

app.Run();

public partial class Program { }
