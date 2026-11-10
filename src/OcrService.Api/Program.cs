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

var builder = WebApplication.CreateBuilder(args);

builder.Logging.AddJsonConsole();
builder.Services.AddHealthChecks();
builder.Services.AddOpenApi();
builder.Services.AddOptions<EngineOptions>()
    .BindConfiguration("Engine")
    .PostConfigure(options =>
    {
        options.ContractsRoot = Path.GetFullPath(options.ContractsRoot, builder.Environment.ContentRootPath);
        options.ManifestPath = Path.GetFullPath(options.ManifestPath, builder.Environment.ContentRootPath);
    })
    .Validate(options =>
    {
        if (!OcrMyPdfEngine.ValidateConfiguration(options)) return false;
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
            options.ManifestSha256);
    });

    builder.Services.TryAddSingleton<G5JobEventContracts>();
builder.Services.AddSingleton(provider => new EngineProcessRunner(provider.GetRequiredService<IOptions<EngineOptions>>().Value));
builder.Services.AddSingleton<IOcrEngine>(provider => new OcrMyPdfEngine(
    provider.GetRequiredService<IOptions<EngineOptions>>().Value, provider.GetRequiredService<EngineProcessRunner>()));
builder.Services.AddSingleton<IOcrProcessor>(provider => new OcrProcessor(
    provider.GetRequiredService<IOcrEngine>(),
    provider.GetRequiredService<EventContracts>(),
    provider.GetRequiredService<IOptions<EngineOptions>>().Value));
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
