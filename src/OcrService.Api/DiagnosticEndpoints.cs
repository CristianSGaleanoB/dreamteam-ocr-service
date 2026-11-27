using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using OcrService.Application.Jobs;
using OcrService.Infrastructure.Persistence;
using PaperlessAcl.Contracts;

namespace OcrService.Api;

/// <summary>Protected diagnostic status (SVC-6). DRAFT security code pending the owner's Critical
/// review. Status is never a result channel: completion reaches the monolith only by event.</summary>
public static class DiagnosticEndpoints
{
    /// <summary>Authorization policy requiring authenticated diagnostics status-read scope.</summary>
    public const string StatusReadPolicy = "OcrStatusRead";

    /// <summary>Snake-case payload-free diagnostic status serialization.</summary>
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter<DiagnosticJobState>(JsonNamingPolicy.SnakeCaseLower) }
    };

    /// <summary>Returns false and registers nothing unless <c>Diagnostics:Enabled</c> is true.</summary>
    /// <param name="services">Existing dependency-injection collection to extend within the selected capability.</param>
    /// <param name="configuration">Host configuration read without changing deployment settings.</param>
    /// <returns>True when diagnostic authentication/status services were explicitly enabled and registered.</returns>
    public static bool AddOcrDiagnostics(this IServiceCollection services, IConfiguration configuration)
    {
        if (!configuration.GetValue<bool>("Diagnostics:Enabled")) return false;
        services.AddOptions<DiagnosticsAuthenticationOptions>().BindConfiguration(DiagnosticsAuthenticationOptions.Section)
            .Validate(options => options.IsValid(), "Invalid diagnostics authentication configuration.").ValidateOnStart();
        if (!services.Any(descriptor => descriptor.ServiceType == typeof(IJobStatusReader)))
            services.AddOcrPersistence(configuration);

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<DiagnosticsAuthenticationOptions>>((jwt, settings) => Configure(jwt, settings.Value));
        services.AddSingleton<IAuthorizationHandler, StatusScopeHandler>();
        services.AddAuthorizationBuilder()
            .AddPolicy(StatusReadPolicy, policy => policy.RequireAuthenticatedUser().AddRequirements(new StatusScopeRequirement()))
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
        return true;
    }

    /// <summary>Maps only protected read-only job status; processing results remain on the event channel.</summary>
    /// <param name="endpoints">Existing endpoint route builder to extend without adding processing-result routes.</param>
    public static void MapOcrDiagnostics(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapGet("/ocr/jobs/{requestId:guid}", GetStatus).RequireAuthorization(StatusReadPolicy);

    /// <summary>Configures issuer, audience, RS256 signature, lifetime and finite metadata/JWKS refresh validation.</summary>
    /// <param name="jwt">Bearer options configured by this composition boundary.</param>
    /// <param name="settings">Validated diagnostics-only token policy.</param>
    private static void Configure(JwtBearerOptions jwt, DiagnosticsAuthenticationOptions settings)
    {
        jwt.Authority = settings.Authority;
        jwt.RequireHttpsMetadata = !settings.AllowInsecureIsolatedAuthority;
        jwt.BackchannelTimeout = TimeSpan.FromSeconds(settings.MetadataTimeoutSeconds);
        jwt.RefreshInterval = TimeSpan.FromSeconds(settings.RefreshIntervalSeconds);
        jwt.AutomaticRefreshInterval = TimeSpan.FromSeconds(settings.AutomaticRefreshIntervalSeconds);
        jwt.RefreshOnIssuerKeyNotFound = true;
        jwt.MapInboundClaims = false;
        jwt.IncludeErrorDetails = false;
        jwt.SaveToken = false;
        jwt.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true, ValidIssuer = settings.Authority,
            ValidateAudience = true, ValidAudience = settings.Audience,
            RequireSignedTokens = true, ValidateIssuerSigningKey = true,
            ValidateLifetime = true, RequireExpirationTime = true,
            ClockSkew = TimeSpan.FromSeconds(settings.ClockSkewSeconds),
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            IncludeTokenOnFailedValidation = false
        };
    }

    /// <summary>Returns safe latest-generation status or bounded not-found/storage/integrity HTTP responses.</summary>
    /// <param name="requestId">Stable request identifier retained across delivery and recovery.</param>
    /// <param name="query">Read-only job status application query.</param>
    /// <param name="user">Authenticated diagnostics caller used only for payload-free audit identity.</param>
    /// <param name="loggers">Factory for safe diagnostic logging.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the bounded HTTP status or JSON response described by this endpoint.</returns>
    private static async Task<IResult> GetStatus(Guid requestId, JobStatusQuery query, ClaimsPrincipal user,
        ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        var logger = loggers.CreateLogger("OcrService.Diagnostics");
        try
        {
            var status = await query.GetAsync(requestId, cancellationToken);
            if (status is null) return Results.NotFound();
            logger.LogInformation(
                "OCR diagnostic status served for {RequestId} generation {AttemptGeneration} correlation {CorrelationId} state {State} client {Client}",
                status.RequestId, status.AttemptGeneration, status.CorrelationId, status.State, user.FindFirstValue("azp"));
            return Results.Json(status, Json);
        }
        catch (OcrStorageException error)
        {
            logger.LogWarning("OCR diagnostic status unavailable for {RequestId}: {StorageFailureKind}", requestId, error.Kind);
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        catch (Exception error) when (error is InvalidDataException or ContractException)
        {
            logger.LogError("OCR diagnostic status rejected an invalid stored record for {RequestId}", requestId);
            return Results.StatusCode(StatusCodes.Status500InternalServerError);
        }
    }

    /// <summary>Marker for the exact configured diagnostic scope requirement.</summary>
    private sealed class StatusScopeRequirement : IAuthorizationRequirement;

    /// <summary>Exact, case-sensitive match on one space-delimited <c>scope</c> claim token.</summary>
    /// <param name="settings">Validated diagnostics-only token policy.</param>
    private sealed class StatusScopeHandler(IOptions<DiagnosticsAuthenticationOptions> settings)
        : AuthorizationHandler<StatusScopeRequirement>
    {
        /// <summary>Succeeds only when a space-delimited scope claim contains the exact configured scope token.</summary>
        /// <param name="context">Health-check execution context.</param>
        /// <param name="requirement">Exact configured diagnostic scope requirement.</param>
        protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, StatusScopeRequirement requirement)
        {
            if (context.User.FindAll("scope").SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Contains(settings.Value.StatusScope, StringComparer.Ordinal))
                context.Succeed(requirement);
            return Task.CompletedTask;
        }
    }
}
