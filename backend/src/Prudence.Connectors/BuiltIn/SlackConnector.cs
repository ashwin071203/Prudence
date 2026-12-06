using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Prudence.Connectors.Sdk;

namespace Prudence.Connectors.BuiltIn;

public sealed class SlackConnector : IConnector, ISyncSource
{
    public const string ApiBase = "https://slack.com/api";
    private const int MaxChannels = 2000;

    public ConnectorManifest Manifest { get; } = new()
    {
        Key = "slack",
        Name = "Slack",
        Version = "1.1.0",
        Category = "Communication",
        Publisher = "PRUDENCE",
        Summary = "Channel conversations and threads from channels the PRUDENCE bot is invited to.",
        Description = "Reads public and private channels only after the bot is invited to them. It does not read direct messages, " +
                      "does not profile individuals and never posts: this connector is read-only.",
        Auth = new AuthSpec
        {
            Kind = AuthKinds.Bearer,
            Fields = [new CredentialField("botToken", "Bot user OAuth token", Placeholder: "xoxb-…",
                Help: "From your Slack app → OAuth & Permissions → Bot User OAuth Token.", Pattern: "^xoxb-[A-Za-z0-9-]+$")],
            Scopes = ["channels:read", "channels:history", "groups:read", "groups:history", "users:read"],
        },
        Resources =
        [
            new ResourceSpec { Key = "channels", Name = "Channels", Description = "Channel names, topics, purposes and membership counts." },
            new ResourceSpec { Key = "messages", Name = "Messages", Description = "Top-level messages in channels the bot belongs to. The first sync reads the last 90 days.", SyncModes = [SyncModesKnown.Incremental], CursorField = "ts", RequiredScopes = ["channels:history"] },
            new ResourceSpec { Key = "members", Name = "Workspace members", Description = "Member ids, names and (with users:read.email) e-mail addresses, used only to recognise the same person across applications. Profile details such as phone, status and time zone are not stored.", SyncModes = [SyncModesKnown.FullRefresh], RequiredScopes = ["users:read"] },
        ],
        Capabilities = new ConnectorCapabilities { Discovery = true, FullRefresh = true, Incremental = true, Webhooks = true, Write = true },
        Permissions = ["Read channel lists", "Read messages in channels the bot is invited to"],
        SetupSteps =
        [
            "Create a Slack app at api.slack.com/apps (From scratch) in your workspace.",
            "OAuth & Permissions → Bot Token Scopes: channels:read, channels:history, groups:read, groups:history, users:read.",
            "Install the app to your workspace and copy the Bot User OAuth Token (xoxb-…).",
            "Invite the bot to each channel PRUDENCE should read: /invite @your-app-name.",
        ],
        Limitations =
        [
            "Channels the bot has not been invited to are listed (public only) but cannot be read.",
            "Private channels are only visible after the bot is invited.",
            "Direct messages are never read.",
            "Thread replies are not read in this version; only top-level channel messages.",
            "Slack rate-limits history reads (Tier 3 ≈ 50 requests/minute); large channels backfill gradually.",
            "Without the optional users:read.email scope, Slack members are matched to other accounts only when a person confirms a suggestion.",
        ],
        DocumentationUrl = "https://api.slack.com/authentication/basics",
    };

    public Task<ConnectionCheck> CheckAsync(ConnectorContext context, CancellationToken ct) => ProviderHttp.CheckAsync(async () =>
    {
        var response = await Call(context, "auth.test", ct);
        var scopes = response.Header("x-oauth-scopes")?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];
        var missing = Manifest.Auth.Scopes.Except(scopes).ToList();
        var warnings = new List<string>();
        if (scopes.Length > 0 && missing.Count > 0) warnings.Add($"Missing scopes: {string.Join(", ", missing)}. Some resources will be unavailable.");
        if (scopes.Any(s => s.StartsWith("im:") || s.StartsWith("mpim:")))
            warnings.Add("The token has direct-message scopes. PRUDENCE never reads DMs; consider removing them.");
        return ConnectionCheck.Success($"{response.Json.Str("user")} in {response.Json.Str("team")}", scopes, warnings);
    });

    public async Task<DiscoveryResult> DiscoverAsync(ConnectorContext context, CancellationToken ct)
    {
        var resources = new List<DiscoveredResource>();
        var limitations = new List<string>();
        var samples = new List<JsonObject>();
        var types = "public_channel,private_channel";
        string? cursor = null;
        var truncated = false;

        while (true)
        {
            ProviderResponse page;
            try
            {
                page = await Call(context, $"conversations.list?types={types}&exclude_archived=true&limit=200" + (cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}"), ct);
            }
            catch (ProviderException ex) when (ex.Status == CheckStatus.Forbidden && types.Contains("private"))
            {
                types = "public_channel";
                limitations.Add("The bot lacks groups:read, so private channels cannot be listed.");
                continue;
            }

            foreach (var channel in page.Json.Objects("channels"))
            {
                if (resources.Count >= MaxChannels) { truncated = true; break; }
                if (samples.Count < 25) samples.Add(channel);
                var member = channel.Bool("is_member") == true;
                var isPrivate = channel.Bool("is_private") == true;
                resources.Add(new DiscoveredResource(
                    $"channel:{channel.Str("id")}", "#" + channel.Str("name"), isPrivate ? "private_channel" : "channel",
                    member ? ResourceAccess.Available : ResourceAccess.Limited,
                    ProviderId: channel.Str("id"),
                    EstimatedCount: channel.Long("num_members"),
                    LimitationReason: member ? null : "The bot is not a member. Invite it with /invite to read messages."));
            }

            cursor = (page.Json?["response_metadata"] as JsonObject).Str("next_cursor");
            if (truncated || string.IsNullOrEmpty(cursor)) break;
        }

        var readable = resources.Count(r => r.Access == ResourceAccess.Available);
        if (resources.Count > 0 && readable == 0) limitations.Add("The bot is not in any channel yet, so no messages can be read.");
        if (truncated) limitations.Add($"Discovery stopped at {MaxChannels} channels.");
        // Members are one workspace-level resource. Selecting it lets PRUDENCE name message authors and match them across applications.
        resources.Add(new DiscoveredResource(MembersResource, "Workspace members", "workspace_members", ResourceAccess.Available,
            LimitationReason: null));
        limitations.Add("Direct messages are excluded by design.");
        return new DiscoveryResult(resources, limitations, truncated,
            new Dictionary<string, IReadOnlyList<FieldSchema>> { ["channel"] = SchemaInference.Infer(samples) });
    }


    // ---------- Sync ----------

    /// <summary>The first sync of a channel reaches back this far.</summary>
    public static readonly TimeSpan HistoryWindow = TimeSpan.FromDays(90);
    private const int MaxMessagesPerRun = 10_000;

    public const string MembersResource = "workspace:members";

    public IReadOnlyList<string> StreamsFor(string resourceType) => resourceType switch
    {
        "channel" or "private_channel" => ["messages"],
        "workspace_members" => ["users"],
        _ => [],
    };

    public async IAsyncEnumerable<SyncMessage> ReadAsync(ConnectorContext context, SyncRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.ResourceKey == MembersResource)
        {
            await foreach (var m in ReadMembersAsync(context, ct)) yield return m;
            yield break;
        }
        var channel = request.ProviderId ?? (request.ResourceKey.StartsWith("channel:") ? request.ResourceKey["channel:".Length..] : null);
        if (channel is null || !System.Text.RegularExpressions.Regex.IsMatch(channel, "^[A-Z0-9]+$"))
            throw new ConnectorConfigurationException($"'{request.ResourceKey}' is not a Slack channel.");

        var oldest = request.Cursor("messages")
            ?? (DateTimeOffset.UtcNow - HistoryWindow).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        string? cursor = null;
        string? newest = null;
        var read = 0;
        do
        {
            var page = await Call(context, $"conversations.history?channel={channel}&limit=200&oldest={Uri.EscapeDataString(oldest)}"
                                           + (cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}"), ct);
            foreach (var message in page.Json.Objects("messages"))
            {
                var ts = message.Str("ts");
                if (ts is null || ts == oldest) continue;
                newest = SyncHelpers.LaterTs(newest, ts);
                var text = message.Str("text") ?? message.Str("subtype") ?? "";
                yield return new RecordMessage(new SourceRecord("messages", ts, message,
                    text.Length > 120 ? text[..120] + "…" : text, null,
                    double.TryParse(ts, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var secs)
                        ? SyncHelpers.Iso(DateTimeOffset.FromUnixTimeMilliseconds((long)(secs * 1000))) : null));
                read++;
            }
            if (read >= MaxMessagesPerRun)
            {
                yield return new LogMessage("warn", $"More than {MaxMessagesPerRun} new messages; older messages in this range were skipped in this run.");
                break;
            }
            cursor = page.Json.Bool("has_more") == true ? (page.Json?["response_metadata"] as JsonObject).Str("next_cursor") : null;
        } while (!string.IsNullOrEmpty(cursor));

        // History is returned newest first, so the checkpoint is written only after the whole range is read.
        if (newest is not null) yield return new StateMessage("messages", newest);
    }

    /// <summary>
    /// Workspace members, minimised to what identity resolution needs. Phone numbers, status, time zone and avatars are
    /// dropped before storage; deactivated members are kept (flagged) so past authorship still resolves.
    /// </summary>
    private static async IAsyncEnumerable<SyncMessage> ReadMembersAsync(ConnectorContext context, [EnumeratorCancellation] CancellationToken ct)
    {
        string? cursor = null;
        do
        {
            var page = await Call(context, "users.list?limit=200" + (cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}"), ct);
            foreach (var user in page.Json.Objects("members"))
            {
                if (user.Str("id") is not { } id) continue;
                var profile = user["profile"] as JsonObject;
                var minimal = new JsonObject
                {
                    ["id"] = id,
                    ["team_id"] = user.Str("team_id"),
                    ["name"] = user.Str("name"),
                    ["real_name"] = user.Str("real_name") ?? profile.Str("real_name"),
                    ["deleted"] = user.Bool("deleted") ?? false,
                    ["is_bot"] = user.Bool("is_bot") == true || user.Bool("is_app_user") == true,
                    ["profile"] = new JsonObject
                    {
                        ["real_name"] = profile.Str("real_name"),
                        ["display_name"] = profile.Str("display_name"),
                        ["email"] = profile.Str("email"),
                        ["title"] = profile.Str("title"),
                    },
                    ["updated"] = user.Long("updated"),
                };
                var name = minimal.Str("real_name") ?? minimal.Str("name") ?? id;
                yield return new RecordMessage(new SourceRecord("users", id, minimal, name, null,
                    user.Long("updated") is { } u ? SyncHelpers.Iso(DateTimeOffset.FromUnixTimeSeconds(u)) : null));
            }
            cursor = (page.Json?["response_metadata"] as JsonObject).Str("next_cursor");
        } while (!string.IsNullOrEmpty(cursor));
        yield return new CompleteMessage("users");
    }

    /// <summary>Slack answers HTTP 200 with ok=false for most errors; translate those into provider exceptions.</summary>
    private static async Task<ProviderResponse> Call(ConnectorContext context, string method, CancellationToken ct)
    {
        var response = await ProviderHttp.GetAsync(context, $"{ApiBase}/{method}", ProviderHttp.Bearer(context.RequireCredential("botToken")), ct);
        if (response.Json.Bool("ok") == true) return response;
        var error = response.Json.Str("error") ?? "unknown_error";
        throw error switch
        {
            "invalid_auth" or "not_authed" or "token_revoked" or "token_expired" or "account_inactive"
                => new ProviderException(CheckStatus.AuthFailed, $"Slack rejected the token ({error})."),
            "missing_scope" => new ProviderException(CheckStatus.Forbidden,
                $"The token is missing a required scope{(response.Json.Str("needed") is { } n ? $": {n}" : "")}."),
            "ratelimited" => new ProviderException(CheckStatus.RateLimited, "Slack is rate limiting requests; try again shortly."),
            _ => new ProviderException(CheckStatus.ProviderError, $"Slack returned an error ({error})."),
        };
    }
}
