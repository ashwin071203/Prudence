using Prudence.Api.Observability;
using System.Security.Claims;
using Prudence.Api.Agents;
using Prudence.Api.Intelligence;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Prudence.Api.Audit;
using Prudence.Api.Auth;
using Prudence.Api.Common;
using Prudence.Api.Ingestion;
using Prudence.Api.Knowledge;
using Prudence.Connectors.Normalization;
using Prudence.Api.Integrations;
using Prudence.Api.Notifications;
using Prudence.Api.Organizations;
using Prudence.Api.Platform;
using Prudence.Connectors;
using Prudence.Connectors.Airbyte;
using Prudence.Connectors.Sdk;
using Prudence.Domain.Organizations;
using Prudence.Infrastructure.Auditing;
using Prudence.Infrastructure.Persistence;
using Prudence.Infrastructure.Security;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

// ---------- Configuration & secrets ----------
var authOptions = config.GetSection("Auth").Get<AuthOptions>() ?? new AuthOptions();
if (string.IsNullOrWhiteSpace(authOptions.SigningKey))
{
    if (!builder.Environment.IsDevelopment() && !builder.Environment.IsEnvironment("Testing"))
        throw new InvalidOperationException("Auth:SigningKey is required outside Development. Set the Auth__SigningKey environment variable (32+ random bytes).");
    // Development convenience: an ephemeral key. Access tokens die on restart; refresh cookies transparently re-issue them.
    authOptions.SigningKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
    builder.Configuration["Auth:SigningKey"] = authOptions.SigningKey;
}
if (authOptions.SigningKey.Length < 32) throw new InvalidOperationException("Auth:SigningKey must be at least 32 characters.");
builder.Services.Configure<AuthOptions>(config.GetSection("Auth"));
builder.Services.PostConfigure<AuthOptions>(o => o.SigningKey = authOptions.SigningKey);

builder.Logging.AddJsonConsole(o => { o.IncludeScopes = true; o.TimestampFormat = "O"; });

// ---------- Persistence ----------
var connectionString = PostgresUrl.ToConnectionString(config.GetConnectionString("Prudence")
    ?? throw new InvalidOperationException("ConnectionStrings:Prudence is not configured. See .env.example."));
builder.Services.AddDbContext<PrudenceDbContext>(o => o
    .UseNpgsql(connectionString, npg => npg.EnableRetryOnFailure(3))
    .UseSnakeCaseNamingConvention());

builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<HttpCurrentActor>();
builder.Services.AddScoped<ICurrentActor>(sp => sp.GetRequiredService<HttpCurrentActor>());
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<PasswordService>();
builder.Services.AddScoped<TokenService>();
builder.Services.AddScoped<AuditWriter>();
builder.Services.AddScoped<NotificationPublisher>();
builder.Services.AddHttpClient("probe", c => c.Timeout = TimeSpan.FromSeconds(2));

// ---------- Connectors & integrations ----------
var secretsOptions = config.GetSection("Secrets").Get<SecretsOptions>() ?? new SecretsOptions();
if (secretsOptions.EncryptionKeys.Values.All(string.IsNullOrWhiteSpace))
    throw new InvalidOperationException("Secrets:EncryptionKeys is required: set Secrets__EncryptionKeys__k1 to 32 random bytes in base64 " +
                                        "(e.g. `openssl rand -base64 32`) and Secrets__ActiveKeyId=k1. It encrypts connector credentials at rest.");
builder.Services.AddSingleton(new SecretProtector(secretsOptions));
var outboundPolicy = new OutboundPolicy
{
    AllowPrivateNetworks = config.GetValue("Connectors:AllowPrivateNetworks", builder.Environment.IsDevelopment()),
    AllowInsecureHttp = config.GetValue("Connectors:AllowInsecureHttp", builder.Environment.IsDevelopment()),
};
builder.Services.AddSingleton(outboundPolicy);
var airbyteOptions = builder.Configuration.GetSection("Airbyte").Get<AirbyteOptions>() ?? new AirbyteOptions();
builder.Services.AddSingleton(airbyteOptions);
builder.Services.AddSingleton<IProcessRunner, ProcessRunner>();
builder.Services.AddSingleton(sp => new ConnectorCatalog([
    .. ConnectorCatalog.Default().Where(c => c.Manifest.Key != AirbyteDockerConnector.Key),
    new AirbyteDockerConnector(airbyteOptions, sp.GetRequiredService<IProcessRunner>()),
]));
builder.Services.AddSingleton<OAuthClients>();
builder.Services.AddScoped<IntegrationService>();
builder.Services.AddHttpClient(IntegrationService.HttpClientName, c =>
{
    c.Timeout = TimeSpan.FromSeconds(30);
    c.MaxResponseContentBufferSize = 16 * 1024 * 1024;
    c.DefaultRequestHeaders.UserAgent.ParseAdd("PRUDENCE-Connector/1.0");
}).ConfigurePrimaryHttpMessageHandler(() => outboundPolicy.CreateHandler());
builder.Services.AddSingleton<IntegrationHealthMonitor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<IntegrationHealthMonitor>());
builder.Services.AddSingleton(builder.Configuration.GetSection("Ingestion").Get<IngestionOptions>() ?? new IngestionOptions());
builder.Services.AddSingleton<SyncSignal>();
builder.Services.AddScoped<SyncEngine>();
builder.Services.AddSingleton<SyncWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SyncWorker>());

// ---------- Knowledge: normalization, graph, memory ----------
builder.Services.AddSingleton(builder.Configuration.GetSection("Knowledge").Get<KnowledgeOptions>() ?? new KnowledgeOptions());
builder.Services.AddSingleton(builder.Configuration.GetSection("Memory").Get<MemoryOptions>() ?? new MemoryOptions());
builder.Services.AddSingleton(_ => NormalizerRegistry.Default());
builder.Services.AddSingleton<KnowledgeSignal>();
builder.Services.AddSingleton<EmbeddingSignal>();
builder.Services.AddSingleton<EmbeddingStatus>();
builder.Services.AddScoped<NormalizationEngine>();
builder.Services.AddScoped<DirectorySync>();
builder.Services.AddScoped<KnowledgeCurator>();
builder.Services.AddScoped<MemorySearch>();
builder.Services.AddHttpClient("ollama", c => c.Timeout = TimeSpan.FromSeconds(120));
builder.Services.AddSingleton<IEmbeddingProvider, OllamaEmbeddingProvider>();
builder.Services.AddSingleton<KnowledgeWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<KnowledgeWorker>());
builder.Services.AddSingleton<EmbeddingWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<EmbeddingWorker>());

// Milestone 5: event intelligence, agents and investigations.
builder.Services.AddSingleton(builder.Configuration.GetSection("Agents").Get<AgentOptions>() ?? new AgentOptions());
builder.Services.AddSingleton<IChatModel, OllamaChatModel>();
builder.Services.AddSingleton<IntelligenceSignal>();
builder.Services.AddScoped<EventEngine>();
builder.Services.AddScoped<AgentTools>();
builder.Services.AddScoped<InvestigationRunner>();
builder.Services.AddScoped<InvestigationService>();
builder.Services.AddSingleton<IntelligenceWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<IntelligenceWorker>());

// Milestone 6: predictions (Python ML service) and decision simulations.
builder.Services.AddSingleton(builder.Configuration.GetSection("Ml").Get<Prudence.Api.Predictions.MlOptions>() ?? new Prudence.Api.Predictions.MlOptions());
builder.Services.AddSingleton(builder.Configuration.GetSection("Predictions").Get<Prudence.Api.Predictions.PredictionOptions>() ?? new Prudence.Api.Predictions.PredictionOptions());
builder.Services.AddHttpClient(Prudence.Api.Predictions.HttpMlClient.HttpClientName);
builder.Services.AddSingleton<Prudence.Api.Predictions.IMlClient, Prudence.Api.Predictions.HttpMlClient>();
builder.Services.AddSingleton<Prudence.Api.Predictions.PredictionSignal>();
builder.Services.AddScoped<Prudence.Api.Predictions.PredictionData>();
builder.Services.AddScoped<Prudence.Api.Predictions.PredictionEngine>();
builder.Services.AddScoped<Prudence.Api.Predictions.PredictionRunner>();
builder.Services.AddScoped<Prudence.Api.Predictions.SimulationEngine>();
builder.Services.AddSingleton<Prudence.Api.Predictions.PredictionWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Prudence.Api.Predictions.PredictionWorker>());
// Milestone 7: recommendations, approvals, action plans, task and calendar writes.
builder.Services.AddSingleton(builder.Configuration.GetSection("Decisions").Get<Prudence.Api.Decisions.DecisionOptions>() ?? new Prudence.Api.Decisions.DecisionOptions());
builder.Services.AddScoped<Prudence.Api.Decisions.RecommendationEngine>();
builder.Services.AddScoped<Prudence.Api.Decisions.DecisionRunner>();
builder.Services.AddScoped<Prudence.Api.Actions.ActionTargets>();
builder.Services.AddScoped<Prudence.Api.Actions.DeadlinePlanner>();
builder.Services.AddScoped<Prudence.Api.Actions.SchedulingService>();
builder.Services.AddScoped<Prudence.Api.Actions.PlanFactory>();
builder.Services.AddScoped<Prudence.Api.Actions.ActionExecutor>();
builder.Services.AddSingleton<Prudence.Api.Decisions.DecisionWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Prudence.Api.Decisions.DecisionWorker>());
// Milestone 8: analytics, operations monitoring and alerts.
builder.Services.AddScoped<Prudence.Api.Analytics.AnalyticsService>();
builder.Services.AddSingleton<Prudence.Api.Observability.ApiUsage>();
builder.Services.AddSingleton(builder.Configuration.GetSection("Operations").Get<Prudence.Api.Observability.OperationsOptions>() ?? new Prudence.Api.Observability.OperationsOptions());
builder.Services.AddHostedService<Prudence.Api.Observability.OperationsMonitor>();
// Milestone 9: the guided Shopping App demo (fictional data, in-process provider sandbox).
builder.Services.AddSingleton(builder.Configuration.GetSection("Demo").Get<Prudence.Api.Demo.DemoOptions>() ?? new Prudence.Api.Demo.DemoOptions());
builder.Services.AddScoped<Prudence.Api.Demo.DemoService>();
builder.Services.AddSingleton<Prudence.Api.Demo.DemoPreparer>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Prudence.Api.Demo.DemoPreparer>());
// Request limits: no endpoint accepts large uploads (custom connector specs are a few hundred kB at most).
builder.WebHost.ConfigureKestrel(k =>
{
    k.Limits.MaxRequestBodySize = config.GetValue<long>("Limits:MaxRequestBodyBytes", 4 * 1024 * 1024);
    k.Limits.MaxRequestHeadersTotalSize = 32 * 1024;
    k.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(30);
    k.AddServerHeader = false;
});

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
    o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
});
builder.Services.AddProblemDetails();
// Malformed request bodies are client errors (400), in every environment.
builder.Services.Configure<Microsoft.AspNetCore.Routing.RouteHandlerOptions>(o => o.ThrowOnBadRequest = false);
builder.Services.AddSignalR().AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()));

// ---------- Authentication ----------
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
{
    o.MapInboundClaims = false;
    o.TokenValidationParameters = new TokenValidationParameters
    {
        ValidIssuer = authOptions.Issuer,
        ValidAudience = authOptions.Audience,
        IssuerSigningKey = TokenService.KeyFrom(authOptions.SigningKey),
        ValidateIssuerSigningKey = true,
        ClockSkew = TimeSpan.FromSeconds(30),
        NameClaimType = PrudenceClaims.Name,
        RoleClaimType = PrudenceClaims.Role,
    };
    o.Events = new JwtBearerEvents
    {
        // SignalR WebSockets cannot send headers; accept the token from the query string for hub paths only.
        OnMessageReceived = ctx =>
        {
            var token = ctx.Request.Query["access_token"];
            if (!string.IsNullOrEmpty(token) && ctx.HttpContext.Request.Path.StartsWithSegments("/hubs")) ctx.Token = token;
            return Task.CompletedTask;
        },
        // Re-check membership on every request so removals and role changes take effect immediately, not at token expiry.
        OnTokenValidated = async ctx =>
        {
            var principal = ctx.Principal!;
            if (!Guid.TryParse(principal.FindFirstValue(PrudenceClaims.UserId), out var userId) ||
                !Guid.TryParse(principal.FindFirstValue(PrudenceClaims.OrganizationId), out var orgId))
            {
                ctx.Fail("Malformed token.");
                return;
            }
            var db = ctx.HttpContext.RequestServices.GetRequiredService<PrudenceDbContext>();
            Role? role;
            bool disabled;
            try
            {
                var row = await db.Memberships.IgnoreQueryFilters().Where(m => m.UserId == userId && m.OrganizationId == orgId)
                    .Select(m => new { m.Role, m.User!.IsDisabled }).SingleOrDefaultAsync(ctx.HttpContext.RequestAborted);
                role = row?.Role;
                disabled = row?.IsDisabled ?? true;
            }
            catch (OperationCanceledException) when (ctx.HttpContext.RequestAborted.IsCancellationRequested)
            {
                ctx.Fail("Request aborted."); // client went away (e.g. navigation); not an error worth logging
                return;
            }
            if (role is null || disabled)
            {
                ctx.Fail("Membership no longer active.");
                return;
            }
            var identity = (ClaimsIdentity)principal.Identity!;
            if (identity.FindFirst(PrudenceClaims.Role) is { } existing) identity.RemoveClaim(existing);
            identity.AddClaim(new Claim(PrudenceClaims.Role, role.Value.ToString()));
        },
    };
});
builder.Services.AddAuthorization();

// ---------- Rate limiting ----------
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.OnRejected = (ctx, _) =>
    {
        ctx.HttpContext.Response.Headers.RetryAfter = "10";
        return ValueTask.CompletedTask;
    };
    // Credential endpoints (login, register, invitation acceptance): strict, brute-force protection.
    o.AddPolicy("auth", ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = config.GetValue("RateLimits:AuthPerMinute", 20), Window = TimeSpan.FromMinutes(1) }));
    // Session upkeep (refresh, logout): called on every page load, so it gets its own, more generous budget.
    o.AddPolicy("session", ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = config.GetValue("RateLimits:SessionPerMinute", 240), Window = TimeSpan.FromMinutes(1) }));
    // Connector operations call third-party APIs; keep them from being used to hammer a provider.
    o.AddPolicy("connector", ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.User.FindFirstValue(PrudenceClaims.UserId) ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = config.GetValue("RateLimits:ConnectorPerMinute", 30), Window = TimeSpan.FromMinutes(1) }));
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.User.FindFirstValue(PrudenceClaims.UserId) ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = config.GetValue("RateLimits:GlobalPerMinute", 600), Window = TimeSpan.FromMinutes(1) }));
});

// ---------- CORS (only needed when the SPA is served from a different origin) ----------
var origins = config.GetSection("Cors:Origins").Get<string[]>() ?? [];
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod().AllowCredentials()));

// ---------- Observability ----------
builder.Services.AddHealthChecks()
    .AddNpgSql(connectionString, name: "postgres", tags: ["ready"])
    .AddCheck<Prudence.Api.Observability.WorkersHealthCheck>("workers", tags: ["ready"]);
var otlpEndpoint = config["Observability:OtlpEndpoint"] ?? config["OTEL_EXPORTER_OTLP_ENDPOINT"];
builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService("prudence-api"))
    .WithTracing(t =>
    {
        t.AddSource(Prudence.Api.Observability.Telemetry.Name)
         .AddAspNetCoreInstrumentation(o => o.Filter = ctx => !ctx.Request.Path.StartsWithSegments("/health") && !ctx.Request.Path.StartsWithSegments("/metrics"))
         // Outgoing calls to providers and the ML service: URLs only (no query strings), never bodies.
         .AddHttpClientInstrumentation(o => o.EnrichWithHttpRequestMessage = (a, r) => a.SetTag("url.full", r.RequestUri?.GetLeftPart(UriPartial.Path)));
        if (!string.IsNullOrWhiteSpace(otlpEndpoint)) t.AddOtlpExporter(o => o.Endpoint = new Uri(otlpEndpoint));
    })
    .WithMetrics(m =>
    {
        m.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation().AddRuntimeInstrumentationIfAvailable().AddMeter(Prudence.Api.Observability.Telemetry.Name).AddPrometheusExporter();
        if (!string.IsNullOrWhiteSpace(otlpEndpoint)) m.AddOtlpExporter(o => o.Endpoint = new Uri(otlpEndpoint));
    });

builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
});

// API reference generated from the endpoints themselves (served at /openapi/v1.json). It lists routes and shapes only.
builder.Services.AddOpenApi(o => o.AddDocumentTransformer((doc, _, _) =>
{
    doc.Info.Title = "PRUDENCE API";
    doc.Info.Description = "Cookie-refreshed bearer tokens (see /api/auth). Every route under /api is tenant-scoped to the organization in the token. Errors are RFC 9457 problem details.";
    return Task.CompletedTask;
}));
var app = builder.Build();

if (config.GetValue("Database:MigrateOnStartup", false))
{
    using var scope = app.Services.CreateScope();
    await scope.ServiceProvider.GetRequiredService<PrudenceDbContext>().Database.MigrateAsync();
}

app.UseForwardedHeaders();
app.UseMiddleware<CorrelationMiddleware>();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseCors();
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();
app.UseApiUsage();

app.MapOpenApi();
app.MapHealthChecks("/health/live", new() { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new() { Predicate = c => c.Tags.Contains("ready") });
// Metrics are operational data: served only on an internal port (not published) or, in Development, on the main port.
// The check uses the socket's local port, not the Host header, which a client could set to anything.
var metricsPort = config.GetValue("Observability:MetricsPort", 0);
if (metricsPort > 0)
    app.UseWhen(ctx => ctx.Connection.LocalPort == metricsPort, metrics => metrics.UseOpenTelemetryPrometheusScrapingEndpoint());
else if (app.Environment.IsDevelopment()) app.MapPrometheusScrapingEndpoint("/metrics");

app.MapAuth();
app.MapMe();
app.MapOrganizations();
app.MapAudit();
app.MapNotifications();
app.MapPlatform();
app.MapIntegrations();
app.MapDeveloper();
app.MapSync();
app.MapData();
app.MapKnowledge();
app.MapMemory();
app.MapIntelligence();
Prudence.Api.Predictions.PredictionEndpoints.MapPredictions(app);
Prudence.Api.Decisions.DecisionEndpoints.MapDecisions(app);
Prudence.Api.Actions.ActionEndpoints.MapActions(app);
Prudence.Api.Analytics.AnalyticsEndpoints.MapAnalytics(app);
Prudence.Api.Demo.DemoEndpoints.MapDemo(app);
app.MapOperations();
app.MapHub<LiveHub>("/hubs/live");

// Unknown /api routes are real 404s; everything else falls through to the single-page app when it is bundled.
app.MapFallback("/api/{**rest}", () => Problems.NotFound("Endpoint"));
if (File.Exists(Path.Combine(app.Environment.WebRootPath ?? "wwwroot", "index.html"))) app.MapFallbackToFile("index.html");

app.Run();

public partial class Program;

internal static class OtelExtensions
{
    // Runtime instrumentation is optional; keep the dependency surface small.
    public static MeterProviderBuilder AddRuntimeInstrumentationIfAvailable(this MeterProviderBuilder b) => b.AddMeter("System.Runtime");
}
