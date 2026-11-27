using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using OcrService.Infrastructure.Providers;
using OcrService.Application.Configuration;
using OcrService.Application.Jobs;

namespace OcrService.Api;

/// <summary>Separate credential control plane. DRAFT pending designated Critical review.</summary>
public static class AzureAdministrationEndpoints
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };
    public static void AddAzureAdministration(this IServiceCollection services, IConfiguration configuration)
    {
        if (!ProviderServices.RuntimeEnabled(configuration)) return;
        if (configuration["Authentication:Audience"] != "ocr-service" || configuration.GetValue<bool>("Authentication:AllowInsecureIsolatedAuthority") || !configuration.GetValue<bool>("Diagnostics:Enabled")) throw new InvalidOperationException("Azure administration requires service JWT authentication.");
        services.AddAuthorizationBuilder()
            .AddPolicy("AzureConfigure", policy => policy.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser().RequireAssertion(context => Machine(context.User, "paperless-django-ocr", "ocr.config.manage")))
            .AddPolicy("AzurePolicyRead", policy => policy.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser().RequireAssertion(context => Machine(context.User, "ocr-svc6-acl", "ocr.policy.read")));
    }
    private static bool Machine(System.Security.Claims.ClaimsPrincipal user, string client, string scope) =>
        user.FindAll("azp").Select(c => c.Value).SequenceEqual([client]) &&
        user.FindAll("scope").SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Contains(scope, StringComparer.Ordinal);

    public static void MapAzureAdministration(this WebApplication app)
    {
        app.MapGet("/admin/azure", (HttpContext context, IAzureConfigurationAdministration store, CancellationToken ct) => Read(context, store, ct))
            .RequireAuthorization("AzureConfigure");
        app.MapGet("/admin/azure/policies", (HttpContext context, IAzureConfigurationAdministration store, CancellationToken ct) => Read(context, store, ct))
            .RequireAuthorization("AzurePolicyRead");
        app.MapPut("/admin/azure", async Task<IResult> (HttpContext context, IAzureConfigurationAdministration store, ILoggerFactory logs, CancellationToken ct) =>
        {
            if (!context.Request.IsHttps || !Guid.TryParse(context.Request.Headers["X-Correlation-ID"], out var correlation)) return Results.BadRequest();
            context.Response.Headers.CacheControl = "no-store";
            try
            {
                var buffer = new byte[8193];
                var count = await context.Request.Body.ReadAtLeastAsync(buffer, buffer.Length, false, ct);
                if (count > 8192) return Results.BadRequest();
                var request = JsonSerializer.Deserialize<AzureConfigurationUpdate>(buffer.AsSpan(0, count), Json);
                if (request is null) return Results.BadRequest();
                var status = await store.UpdateAsync(request, "paperless-django-ocr", correlation, ct);
                logs.CreateLogger("OcrService.AzureAdministration").LogInformation(
                    "Azure configuration persisted revision {Revision} authorized {Authorized} correlation {CorrelationId}", status.Revision, status.Authorized, correlation);
                return Results.Json(status, Json);
            }
            catch (AzureConfigurationConflict) { return Results.Conflict(new { error = "OCR_CONFIGURATION_CONFLICT" }); }
            catch (Exception error) when (error is AzureConfigurationInvalid or JsonException or BadHttpRequestException or ArgumentException)
            { return Results.BadRequest(new { error = "OCR_CONFIGURATION_INVALID" }); }
            catch (Exception error) when (error is OcrStorageException or IOException or InvalidDataException or System.Security.Cryptography.CryptographicException or InvalidOperationException)
            { return Results.Json(new { error = "OCR_CONFIGURATION_UNAVAILABLE" }, statusCode: 503); }
        }).RequireAuthorization("AzureConfigure");
    }
    private static async Task<IResult> Read(HttpContext context, IAzureConfigurationAdministration store, CancellationToken ct)
    {
        if (!context.Request.IsHttps || !Guid.TryParse(context.Request.Headers["X-Correlation-ID"], out _)) return Results.BadRequest();
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var status = await store.ReadAsync(ct);
            return Results.Json(status, Json);
        }
        catch (Exception error) when (error is OcrStorageException or IOException or InvalidDataException or System.Security.Cryptography.CryptographicException or InvalidOperationException)
        { return Results.Json(new { error = "OCR_CONFIGURATION_UNAVAILABLE" }, statusCode: 503); }
    }
}
