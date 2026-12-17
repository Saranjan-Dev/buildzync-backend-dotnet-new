
using System.Reflection;
using BuildZync.Api;
using BuildZync.Api.Endpoints.ActiveProject;
using BuildZync.Api.Endpoints.AdminGovernance;
using BuildZync.Api.Endpoints.AiServices;
using BuildZync.Api.Endpoints.Identity;
using BuildZync.Api.Endpoints.Owner.Workspace;
using BuildZync.Api.Endpoints.Shared;
using BuildZync.Api.Endpoints.Shared.Ai;
using BuildZync.Api.Endpoints.Tender;
using BuildZync.Application.Features.AiServices;
using BuildZync.Infrastructure.Ai.Providers;
using BuildZync.Application.Identity.Sessions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.HttpOverrides;
using BuildZync.Api.Authentication;
using BuildZync.Api.OpenApi;
using BuildZync.Infrastructure.Identity;
using BuildZync.Application.DependencyInjection;
using BuildZync.Infrastructure.DependencyInjection;
using BuildZync.Infrastructure.Persistence;
using BuildZync.Infrastructure.Persistence.Seeding;
using Microsoft.Extensions.DependencyInjection.Extensions;

var builder = WebApplication.CreateBuilder(args);

// Container host dynamic PORT support (e.g., Render.com injects PORT; preserves local ASPNETCORE_URLS / --urls)
var containerPort = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrWhiteSpace(containerPort)
    && int.TryParse(containerPort, out var parsedPort)
    && parsedPort is > 0 and <= 65535
    && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")))
{
    builder.WebHost.UseUrls($"http://0.0.0.0:{parsedPort}");
}

// Trust reverse-proxy forwarded headers (Render / Cloudflare TLS termination)
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

// OpenAPI document generation
builder.Services.AddBuildZyncOpenApi();

// Use managed machine-store signing keys when configured. If neither issuer nor key set
// is supplied, protected routes receive a fail-closed authentication scheme. Partial
// configuration is a startup error so a deployment cannot silently weaken validation.
var configuredSessionIssuer = builder.Configuration["BuildZync:Session:Issuer"];
var configuredSigningThumbprints = builder.Configuration.GetSection("BuildZync:Session:SigningCertificateThumbprints").Get<string[]>() ?? [];
var configuredSigningKeyPem = builder.Configuration["BuildZync:Session:SigningKeyPem"];
var isDirectApiHost = string.Equals(Assembly.GetEntryAssembly()?.GetName().Name, "BuildZync.Api", StringComparison.Ordinal);
var localDevIssuer = builder.Configuration["BuildZync:LocalDev:SessionIssuer"];
var localDevKeyPem = builder.Configuration["BuildZync:LocalDev:SigningKeyPem"];
var localDevGateApproved = builder.Environment.IsDevelopment()
    && isDirectApiHost
    && !string.IsNullOrWhiteSpace(localDevIssuer)
    && !string.IsNullOrWhiteSpace(localDevKeyPem)
    && builder.Configuration.GetValue<bool>("BuildZync:LocalDev:EnableSessionIssuance");
var configuredUseDevelopmentKey = builder.Configuration.GetValue("BuildZync:Session:UseDevelopmentKey", false);
var allowEphemeralForTests = builder.Configuration.GetValue("BuildZync:Session:AllowEphemeralSigningKeyForTests", false);

if (string.IsNullOrWhiteSpace(configuredSessionIssuer)
    && configuredSigningThumbprints.Length == 0
    && string.IsNullOrWhiteSpace(configuredSigningKeyPem)
    && !configuredUseDevelopmentKey
    && !localDevGateApproved)
{
    builder.Services.AddAuthentication("BuildZyncUnavailable")
        .AddScheme<AuthenticationSchemeOptions, UnavailableSessionAuthenticationHandler>("BuildZyncUnavailable", _ => { });
}
else if (configuredSigningThumbprints.Length > 0)
{
    if (string.IsNullOrWhiteSpace(configuredSessionIssuer))
    {
        throw new InvalidOperationException("BuildZync session issuer and managed signing certificates must be configured together.");
    }

    BuildZyncAccessTokenPolicy.ValidateIssuer(configuredSessionIssuer);
    var signingKeys = new CertificateStoreBuildZyncSigningKeyProvider(configuredSigningThumbprints);
    builder.Services.AddSingleton<IBuildZyncSigningKeyProvider>(signingKeys);
    builder.Services.AddBuildZyncJwtBearerAuthentication(configuredSessionIssuer, signingKeys);
    builder.Services.AddSingleton(sp => new BuildZyncAccessTokenIssuer(
        configuredSessionIssuer,
        signingKeys,
        sp.GetService<ISessionIssuanceGate>()));
}
else if (!string.IsNullOrWhiteSpace(configuredSigningKeyPem))
{
    if (string.IsNullOrWhiteSpace(configuredSessionIssuer))
    {
        throw new InvalidOperationException("BuildZync session issuer and PEM signing key must be configured together.");
    }

    BuildZyncAccessTokenPolicy.ValidateIssuer(configuredSessionIssuer);
    var signingKeys = new DevelopmentUserSecretsSigningKeyProvider(configuredSigningKeyPem);
    builder.Services.AddSingleton<IBuildZyncSigningKeyProvider>(signingKeys);
    builder.Services.AddBuildZyncJwtBearerAuthentication(configuredSessionIssuer, signingKeys);
    builder.Services.AddSingleton(sp => new BuildZyncAccessTokenIssuer(
        configuredSessionIssuer,
        signingKeys,
        sp.GetService<ISessionIssuanceGate>()));
}
else if (configuredUseDevelopmentKey
    && !string.IsNullOrWhiteSpace(configuredSessionIssuer)
    && (builder.Environment.IsDevelopment() || allowEphemeralForTests))
{
    BuildZyncAccessTokenPolicy.ValidateIssuer(configuredSessionIssuer);
    var signingKeys = new DevelopmentBuildZyncSigningKeyProvider();
    builder.Services.AddSingleton<IBuildZyncSigningKeyProvider>(signingKeys);
    builder.Services.AddBuildZyncJwtBearerAuthentication(configuredSessionIssuer, signingKeys);
    builder.Services.AddSingleton(sp => new BuildZyncAccessTokenIssuer(
        configuredSessionIssuer,
        signingKeys,
        sp.GetService<ISessionIssuanceGate>()));
}
else if (localDevGateApproved)
{
    BuildZyncAccessTokenPolicy.ValidateIssuer(localDevIssuer!);
    var devSigningKeys = new DevelopmentUserSecretsSigningKeyProvider(localDevKeyPem!);
    var devGate = new DevelopmentConfiguredSessionIssuanceGate(true);
    builder.Services.AddSingleton<IBuildZyncSigningKeyProvider>(devSigningKeys);
    builder.Services.AddSingleton<ISessionIssuanceGate>(devGate);
    builder.Services.AddBuildZyncJwtBearerAuthentication(localDevIssuer!, devSigningKeys);
    builder.Services.AddSingleton(new BuildZyncAccessTokenIssuer(localDevIssuer!, devSigningKeys, devGate));
}
else
{
    throw new InvalidOperationException("BuildZync session issuer and managed signing certificates must be configured together.");
}
builder.Services.AddAuthorization();

var sessionOrigins = builder.Configuration.GetSection("BuildZync:Session:AllowedOrigins").Get<string[]>() ?? [];
var envAllowedOrigins = (builder.Configuration["ALLOWED_ORIGINS"] ?? string.Empty)
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
var explicitAllowedOrigins = new HashSet<string>(
    sessionOrigins.Concat(envAllowedOrigins)
        .Where(o => !string.IsNullOrWhiteSpace(o))
        .Select(o => o.Trim().TrimEnd('/')),
    StringComparer.OrdinalIgnoreCase);

static bool IsAllowedCorsOrigin(string? origin, HashSet<string> explicitOrigins, bool isDevelopment)
{
    if (string.IsNullOrWhiteSpace(origin))
    {
        return false;
    }

    var normalized = origin.Trim().TrimEnd('/');
    if (explicitOrigins.Contains(normalized))
    {
        return true;
    }

    if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri))
    {
        return false;
    }

    if (isDevelopment && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && uri.IsLoopback)
    {
        return true;
    }

    return false;
}

void ConfigureBuildZyncCors(CorsPolicyBuilder policy)
{
    var isDev = builder.Environment.IsDevelopment();
    policy.SetIsOriginAllowed(origin => IsAllowedCorsOrigin(origin, explicitAllowedOrigins, isDev))
        .AllowCredentials()
        .AllowAnyMethod()
        .AllowAnyHeader()
        .WithExposedHeaders("ETag");
}

var sessionSameSite = builder.Configuration["BuildZync:Session:SameSite"]?.Trim();
if (!string.IsNullOrEmpty(sessionSameSite)
    && !new[] { "Lax", "Strict", "None" }.Contains(sessionSameSite, StringComparer.OrdinalIgnoreCase))
{
    throw new InvalidOperationException("BuildZync:Session:SameSite must be Strict, Lax, or None.");
}

builder.Services.AddCors(options =>
{
    options.AddPolicy("BuildZyncSessionBrowser", ConfigureBuildZyncCors);
    options.AddDefaultPolicy(ConfigureBuildZyncCors);
});

// BuildZync application, object storage (Cloudflare R2 presigned / local dev fallback), and database
builder.Services.AddSingleton<RealtimeEventBus>();
builder.Services.AddBuildZyncApplication();
builder.Services.AddBuildZyncObjectStorage(builder.Configuration);
builder.Services.Configure<GeminiOptions>(builder.Configuration.GetSection(GeminiOptions.SectionName));
builder.Services.PostConfigure<GeminiOptions>(options =>
{
    if (string.IsNullOrWhiteSpace(options.ApiKey))
    {
        var fallbackKey = builder.Configuration["Gemini:ApiKey"]
            ?? builder.Configuration["BuildZync:Ai:ApiKey"];
        if (!string.IsNullOrWhiteSpace(fallbackKey))
        {
            options.ApiKey = fallbackKey.Trim();
        }
    }
});
builder.Services.AddHttpClient<IGeminiApiClient, GeminiApiClient>();

builder.Services.AddGoogleOidcAuthentication(
    builder.Configuration,
    builder.Environment);

builder.Services.AddBuildZyncPersistence(
    BuildZyncConnection.Require(
        builder.Configuration.GetConnectionString(
            BuildZyncConnection.Name)));

if (localDevGateApproved)
{
    builder.Services.Replace(ServiceDescriptor.Singleton<ISessionIssuanceGate>(_ => new DevelopmentConfiguredSessionIssuanceGate(true)));
}
else if ((configuredSigningThumbprints.Length > 0 || !string.IsNullOrWhiteSpace(configuredSigningKeyPem) || configuredUseDevelopmentKey)
    && !string.IsNullOrWhiteSpace(configuredSessionIssuer))
{
    var enableIssuance = builder.Configuration.GetValue("BuildZync:Session:EnableIssuance", true);
    builder.Services.AddSingleton<ISessionIssuanceGate>(new ConfiguredSessionIssuanceGate(enableIssuance));
}

// Existing Dev2 features
builder.Services.AddExecutionAndAdminPolicies();

// Synthetic fixtures: disabled in Production
var enableSyntheticFixtures =
    builder.Configuration.GetValue(
        "BuildZync:EnableSyntheticFixtures",
        false);

builder.Services.AddSyntheticExecutionFixtures(
    builder.Environment,
    enableSyntheticFixtures);

var app = builder.Build();

await DevelopmentAdminSeeder.SeedIfConfiguredAsync(
    app.Services,
    app.Environment,
    builder.Configuration,
    isDirectApiHost);

await BuildZyncPlatformSeeder.SeedIfDevelopmentAsync(
    app.Services,
    app.Environment,
    isDirectApiHost);

// OpenAPI + Swagger UI: Development only
if (app.Environment.IsDevelopment())
{
    app.UseBuildZyncSwaggerUi();
}

app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
        if (!context.Response.HasStarted)
        {
            context.Response.StatusCode = 499; // Client Closed Request
        }
    }
});

app.UseForwardedHeaders();
if (!app.Environment.IsDevelopment() && string.IsNullOrWhiteSpace(containerPort))
{
    app.UseHttpsRedirection();
}
app.UseCors("BuildZyncSessionBrowser");
app.UseAuthentication();
app.UseAuthorization();
app.UseBuildZyncRealtimeBroadcast();

// Infrastructure, Object Storage & Health
app.MapBuildZyncHealth();
app.MapRealtimeEventEndpoints();
app.MapFileStorageEndpoints();
app.MapMobileReleaseAndWebhookEndpoints();

// Shared Identity & Session Endpoints
app.MapGoogleAuthEndpoints();
app.MapSharedIdentityAuthEndpoints();
app.MapBuildZyncSessionEndpoints();

// Project Owner Endpoints
app.MapProjectOwnerAuthEndpoints();
app.MapOwnerWorkspaceEndpoints();
app.MapOwnerWorkspaceExtendedEndpoints();
app.MapOwnerAdvisoryEndpoints();
app.MapOwnerTaskEndpoints();
app.MapOwnerQualityEndpoints();
app.MapOwnerDailyReportEndpoints();
app.MapOwnerDocumentEndpoints();
app.MapOwnerVariationEndpoints();
app.MapOwnerClaimEndpoints();
app.MapOwnerHandoverEndpoints();
app.MapOwnerPaymentProofEndpoints();
app.MapOwnerEvidenceEndpoints();

// Contractor PM Endpoints
app.MapContractorAuthEndpoints();
app.MapContractorCompanyEndpoints();
app.MapContractorOperationsEndpoints();
app.MapContractorActiveExecutionEndpoints();
app.MapContractorVaultEndpoints();
app.MapContractorTaskEndpoints();
app.MapContractorQualityEndpoints();
app.MapContractorDailyReportEndpoints();
app.MapContractorDocumentEndpoints();
app.MapContractorAttendanceEndpoints();
app.MapContractorProcurementEndpoints();
app.MapContractorVariationEndpoints();
app.MapContractorClaimEndpoints();
app.MapContractorHandoverEndpoints();
app.MapContractorPaymentProofEndpoints();
app.MapActiveProjectWorkforceEndpoints();
app.MapContractorTaskExecutionEndpoints();
app.MapActiveProjectStaffingEndpoints();
app.MapActiveProjectNotificationEndpoints();
app.MapActiveProjectForecastEndpoints();

// Site Supervisor Endpoints
app.MapSiteSupervisorAuthEndpoints();
app.MapSupervisorOperationsEndpoints();
app.MapSupervisorAttendanceEndpoints();
app.MapSupervisorDailyReportEndpoints();
app.MapSupervisorEvidenceEndpoints();
app.MapSupervisorProcurementEndpoints();
app.MapSupervisorQualityEndpoints();
app.MapSupervisorTaskExecutionEndpoints();

// Platform Admin Endpoints
app.MapAdminAuthEndpoints();
app.MapAdminGovernanceSkeletonEndpoints();
app.MapAdminGovernanceOperationalEndpoints();
app.MapAdminVerificationAndAuditEndpoints();
app.MapAdminPlatformDirectoryEndpoints();

// Tender & Shared Active Project Endpoints
app.MapApprovedTenderHandlers();
app.MapTenderCoreEndpoints();
app.MapAgreementLifecycleEndpoints();
app.MapTenderExtendedEndpoints();
app.MapActiveProjectSkeletonEndpoints();
app.MapActiveProjectReadEndpoints();
app.MapSharedTaskEndpoints();
app.MapSharedTaskExecutionEndpoints();
app.MapSharedDailyReportEndpoints();
app.MapSharedDocumentEndpoints();
app.MapSharedProcurementEndpoints();
app.MapSharedVariationEndpoints();
app.MapSharedClaimEndpoints();
app.MapSharedHandoverEndpoints();
app.MapActiveProjectEvidenceEndpoints();
app.MapActiveProjectChatEndpoints();
app.MapActiveProjectAnnouncementEndpoints();
app.MapActiveProjectCompletionEndpoints();
app.MapTrilingualAiEndpoints();

app.Run();

public partial class Program;
