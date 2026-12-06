using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Prudence.Connectors.Sdk;

namespace Prudence.Api.Integrations;

public sealed class OAuthClientOptions
{
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
}

public sealed record OAuthTokens(string AccessToken, string? RefreshToken, DateTimeOffset? ExpiresAt, string? Scope);

/// <summary>
/// OAuth 2.0 authorization-code flow with PKCE (S256) for connectors that declare <see cref="OAuthSpec"/>.
/// Provider app credentials come from configuration (Connectors:OAuth:{provider}:ClientId/ClientSecret) and are
/// never sent to the browser.
/// </summary>
public sealed class OAuthClients(IConfiguration config, IHttpClientFactory httpFactory)
{
    public const string CallbackPath = "/api/integrations/oauth/callback";

    public OAuthClientOptions? For(string provider)
    {
        var options = config.GetSection($"Connectors:OAuth:{provider}").Get<OAuthClientOptions>();
        return options is { ClientId.Length: > 0, ClientSecret.Length: > 0 } ? options : null;
    }

    public bool IsConfigured(string provider) => For(provider) is not null;

    public string RedirectUri => (config["App:PublicUrl"] ?? "http://localhost:5173").TrimEnd('/') + CallbackPath;

    public static (string Verifier, string Challenge) CreatePkce()
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return (verifier, challenge);
    }

    public string AuthorizationUrl(OAuthSpec spec, IEnumerable<string> scopes, string state, string challenge)
    {
        var client = For(spec.Provider) ?? throw new InvalidOperationException($"OAuth for {spec.Provider} is not configured.");
        var query = new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = client.ClientId!,
            ["redirect_uri"] = RedirectUri,
            ["scope"] = string.Join(' ', scopes),
            ["state"] = state,
        };
        if (spec.UsePkce)
        {
            query["code_challenge"] = challenge;
            query["code_challenge_method"] = "S256";
        }
        foreach (var (k, v) in spec.ExtraAuthorizeParameters) query[k] = v;
        return spec.AuthorizeUrl + "?" + string.Join('&', query.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
    }

    public Task<OAuthTokens> ExchangeCodeAsync(OAuthSpec spec, string code, string verifier, CancellationToken ct) =>
        TokenRequestAsync(spec, new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = RedirectUri,
            ["code_verifier"] = verifier,
        }, previousRefreshToken: null, ct);

    public Task<OAuthTokens> RefreshAsync(OAuthSpec spec, string refreshToken, CancellationToken ct) =>
        TokenRequestAsync(spec, new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
        }, refreshToken, ct);

    /// <summary>Best-effort token revocation when an integration is removed. Returns whether the provider confirmed it.</summary>
    public async Task<bool> RevokeAsync(OAuthSpec spec, string token, CancellationToken ct)
    {
        if (spec.Provider != "google") return false;
        try
        {
            using var http = httpFactory.CreateClient(IntegrationService.HttpClientName);
            using var response = await http.PostAsync("https://oauth2.googleapis.com/revoke",
                new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = token }), ct);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    private async Task<OAuthTokens> TokenRequestAsync(OAuthSpec spec, Dictionary<string, string> form, string? previousRefreshToken, CancellationToken ct)
    {
        var client = For(spec.Provider) ?? throw new ProviderException(CheckStatus.Misconfigured, $"OAuth for {spec.Provider} is not configured on this server.");
        using var http = httpFactory.CreateClient(IntegrationService.HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Post, spec.TokenUrl) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Uri.EscapeDataString(client.ClientId!)}:{Uri.EscapeDataString(client.ClientSecret!)}")));
        request.Headers.Accept.ParseAdd("application/json");

        HttpResponseMessage response;
        try { response = await http.SendAsync(request, ct); }
        catch (HttpRequestException) { throw new ProviderException(CheckStatus.Unreachable, "Could not reach the authorization server."); }

        using (response)
        {
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) as JsonObject;
            if (!response.IsSuccessStatusCode || body.Str("access_token") is not { } access)
            {
                var error = body.Str("error") ?? $"HTTP {(int)response.StatusCode}";
                throw new ProviderException(error is "invalid_grant" ? CheckStatus.AuthFailed : CheckStatus.ProviderError,
                    error is "invalid_grant"
                        ? "The authorization was revoked or expired. Reconnect the integration."
                        : $"The authorization server refused the request ({error}).");
            }
            var expiresIn = body.Long("expires_in");
            return new OAuthTokens(access, body.Str("refresh_token") ?? previousRefreshToken,
                expiresIn is null ? null : DateTimeOffset.UtcNow.AddSeconds(expiresIn.Value), body.Str("scope"));
        }
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
