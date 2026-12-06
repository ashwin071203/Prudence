using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace Prudence.Tests.Integration;

/// <summary>Boots the real API against a throwaway PostgreSQL + pgvector container.</summary>
public sealed class ApiFixture : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly PostgreSqlContainer _pg = new PostgreSqlBuilder("pgvector/pgvector:pg17").Build();

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public Task InitializeAsync() => _pg.StartAsync();

    async Task IAsyncLifetime.DisposeAsync()
    {
        await base.DisposeAsync();
        await _pg.DisposeAsync();
    }


    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Prudence", _pg.GetConnectionString());
        builder.UseSetting("Database:MigrateOnStartup", "true");
        builder.UseSetting("Auth:SigningKey", "integration-test-signing-key-that-is-long-enough-0123456789");
        builder.UseSetting("Auth:CookieSecure", "false");
        builder.UseSetting("Auth:RefreshReuseGraceSeconds", "2");
        builder.UseSetting("RateLimits:AuthPerMinute", "10000");
        builder.UseSetting("Ollama:BaseUrl", "");
        builder.UseSetting("Secrets:EncryptionKeys:test", "MDEyMzQ1Njc4OWFiY2RlZjAxMjM0NTY3ODlhYmNkZWY=");
        builder.UseSetting("Secrets:ActiveKeyId", "test");
        builder.UseSetting("Connectors:HealthMonitorEnabled", "false");
        builder.UseSetting("Connectors:OAuth:google:ClientId", "test-client.apps.googleusercontent.com");
        builder.UseSetting("Connectors:OAuth:google:ClientSecret", "test-client-secret");
        builder.UseSetting("RateLimits:ConnectorPerMinute", "10000");
        // Tests drive the sync worker explicitly so every assertion sees a finished job.
        builder.UseSetting("Ingestion:WorkerEnabled", "false");
        builder.UseSetting("Airbyte:DockerEnabled", "false");
        // Tests drive normalization and embedding explicitly too.
        builder.UseSetting("Knowledge:WorkerEnabled", "false");
        // …and event detection and investigations.
        builder.UseSetting("Agents:WorkerEnabled", "false");
        builder.UseSetting("Predictions:WorkerEnabled", "false");
        builder.UseSetting("Decisions:WorkerEnabled", "false");
        builder.UseSetting("Operations:MonitorEnabled", "false");
        builder.UseSetting("Demo:PrepareInBackground", "false");
        builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient(Prudence.Api.Integrations.IntegrationService.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Providers.CreateHandler());
            services.AddSingleton<Prudence.Api.Knowledge.IEmbeddingProvider>(Embeddings);
            services.AddSingleton<Prudence.Api.Agents.IChatModel>(Chat);
            services.AddSingleton<Prudence.Api.Predictions.IMlClient>(Ml);
        });
    }

    public FakeProviders Providers { get; } = new();
    public FakeEmbeddings Embeddings { get; } = new();
    public FakeChatModel Chat { get; } = new();
    public FakeMlClient Ml { get; } = new();

    /// <summary>Runs the prediction engine for one organization, as the worker would.</summary>
    public async Task<Prudence.Api.Predictions.PredictionEngine.RunResult> RunPredictionsAsync(Guid organizationId, bool retrain = false)
    {
        using var scope = Services.CreateScope();
        var actor = scope.ServiceProvider.GetRequiredService<Prudence.Api.Common.HttpCurrentActor>();
        actor.OverrideOrganizationId = organizationId;
        actor.OverrideKind = "system";
        return (await scope.ServiceProvider.GetRequiredService<Prudence.Api.Predictions.PredictionRunner>().RunAsync(organizationId, retrain, null, CancellationToken.None))!;
    }

    /// <summary>Refreshes recommendations for one organization, as the worker would.</summary>
    public async Task<Prudence.Api.Decisions.RecommendationEngine.RunResult> RunDecisionsAsync(Guid organizationId)
    {
        using var scope = Services.CreateScope();
        var actor = scope.ServiceProvider.GetRequiredService<Prudence.Api.Common.HttpCurrentActor>();
        actor.OverrideOrganizationId = organizationId;
        actor.OverrideKind = "system";
        return (await scope.ServiceProvider.GetRequiredService<Prudence.Api.Decisions.DecisionRunner>().RunAsync(organizationId, CancellationToken.None))!;
    }

    /// <summary>Runs the decision worker pass (recommendations and plan monitoring) for every organization.</summary>
    public Task RunDecisionWorkerAsync() => Services.GetRequiredService<Prudence.Api.Decisions.DecisionWorker>().RunOnceAsync(CancellationToken.None);

    /// <summary>Runs event detection for the organization (as the worker would after a sync).</summary>
    public Task ScanEventsAsync(Guid organizationId) =>
        Services.GetRequiredService<Prudence.Api.Agents.IntelligenceWorker>().ProcessEventsAsync(organizationId, CancellationToken.None);

    /// <summary>Runs queued investigations until none are left; returns how many ran.</summary>
    public async Task<int> RunInvestigationsAsync()
    {
        var worker = Services.GetRequiredService<Prudence.Api.Agents.IntelligenceWorker>();
        var ran = 0;
        while (await worker.RunInvestigationOnceAsync(CancellationToken.None)) ran++;
        return ran;
    }

    /// <summary>Normalizes everything pending for the organization, then embeds new memory passages.</summary>
    public async Task RunKnowledgeAsync(Guid organizationId)
    {
        var worker = Services.GetRequiredService<Prudence.Api.Knowledge.KnowledgeWorker>();
        for (var i = 0; i < 20 && await worker.ProcessOrganizationAsync(organizationId, CancellationToken.None); i++) { }
        var embedder = Services.GetRequiredService<Prudence.Api.Knowledge.EmbeddingWorker>();
        if (!Embeddings.Unavailable)
            while (await embedder.RunOnceAsync(CancellationToken.None) > 0) { }
    }

    /// <summary>Runs queued sync jobs until the queue is empty and returns how many ran.</summary>
    public async Task<int> RunSyncJobsAsync()
    {
        var worker = Services.GetRequiredService<Prudence.Api.Ingestion.SyncWorker>();
        var ran = 0;
        while (await worker.RunNextAsync(CancellationToken.None)) ran++;
        return ran;
    }

    /// <summary>A client with its own cookie jar (refresh cookie) and optional bearer token.</summary>
    public HttpClient NewClient() => CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

    public async Task<Session> RegisterAsync(string? org = null, string? email = null)
    {
        var client = NewClient();
        var n = Guid.NewGuid().ToString("N")[..8];
        var res = await client.PostAsJsonAsync("/api/auth/register", new
        {
            organizationName = org ?? $"Org {n}",
            displayName = $"Owner {n}",
            email = email ?? $"owner-{n}@example.test",
            password = "Str0ng-Passw0rd!",
        });
        res.EnsureSuccessStatusCode();
        return await Session.FromAsync(client, res);
    }

    public async Task<Session> InviteAndAcceptAsync(Session inviter, string role)
    {
        var n = Guid.NewGuid().ToString("N")[..8];
        var email = $"{role.ToLowerInvariant()}-{n}@example.test";
        var inv = await inviter.Client.PostAsJsonAsync("/api/invitations", new { email, role });
        inv.EnsureSuccessStatusCode();
        var body = await inv.Content.ReadFromJsonAsync<JsonElement>(Json);
        var token = body.GetProperty("acceptUrl").GetString()!.Split("/invite/")[1];
        var client = NewClient();
        var res = await client.PostAsJsonAsync("/api/auth/invitations/accept", new { token, displayName = $"Member {n}", password = "Str0ng-Passw0rd!" });
        res.EnsureSuccessStatusCode();
        return await Session.FromAsync(client, res);
    }
}

public sealed record Session(HttpClient Client, string AccessToken, Guid OrganizationId, Guid UserId, JsonElement Body)
{
    public static async Task<Session> FromAsync(HttpClient client, HttpResponseMessage res)
    {
        var body = await res.Content.ReadFromJsonAsync<JsonElement>(ApiFixture.Json);
        var token = body.GetProperty("accessToken").GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return new Session(client, token, body.GetProperty("organization").GetProperty("id").GetGuid(), body.GetProperty("user").GetProperty("id").GetGuid(), body);
    }
}

[CollectionDefinition("api")]
public sealed class ApiCollection : ICollectionFixture<ApiFixture>;
