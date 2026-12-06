using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Prudence.Connectors.Sdk;

namespace Prudence.Connectors.BuiltIn;

public static class Google
{
    public const string Provider = "google";

    public static OAuthSpec OAuth => new()
    {
        Provider = Provider,
        AuthorizeUrl = "https://accounts.google.com/o/oauth2/v2/auth",
        TokenUrl = "https://oauth2.googleapis.com/token",
        UsePkce = true,
        // offline + consent guarantee a refresh token; include_granted_scopes enables incremental consent later.
        ExtraAuthorizeParameters = new Dictionary<string, string>
        {
            ["access_type"] = "offline",
            ["prompt"] = "consent",
            ["include_granted_scopes"] = "true",
        },
    };

    public static readonly IReadOnlyList<string> CommonSetup =
    [
        "A deployment administrator creates an OAuth client (type: Web application) in Google Cloud Console → APIs & Services → Credentials.",
        "Authorized redirect URI: {PUBLIC_URL}/api/integrations/oauth/callback",
        "Set Connectors__OAuth__google__ClientId and Connectors__OAuth__google__ClientSecret on the server.",
        "Then select Connect: you are sent to Google to approve the read-only scopes listed here.",
    ];

    internal static Task<ProviderResponse> Get(ConnectorContext context, string url, CancellationToken ct) =>
        ProviderHttp.GetAsync(context, url, ProviderHttp.Bearer(context.RequireCredential("access_token")), ct);

    internal static IReadOnlyList<string> GrantedScopes(ConnectorContext context) =>
        context.Credential("scope")?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
}

public sealed class GoogleDriveConnector : IConnector, ISyncSource
{
    public const string MetadataScope = "https://www.googleapis.com/auth/drive.metadata.readonly";

    public ConnectorManifest Manifest { get; } = new()
    {
        Key = "google-drive",
        Name = "Google Drive",
        Version = "1.0.0",
        Category = "Knowledge",
        Publisher = "PRUDENCE",
        Summary = "File and folder metadata from My Drive and shared drives.",
        Description = "Reads file names, types, owners, sharing and modification history with a metadata-only scope. " +
                      "File contents are not read in this version; Google enforces that at the token level.",
        Auth = new AuthSpec { Kind = AuthKinds.OAuth2, OAuth = Google.OAuth, Scopes = ["openid", "email", MetadataScope] },
        Resources =
        [
            new ResourceSpec { Key = "drives", Name = "Drives", Description = "My Drive and shared drives the account belongs to." },
            new ResourceSpec { Key = "files", Name = "File metadata", Description = "Names, MIME types, owners, sharing, modified times.", SyncModes = [SyncModesKnown.FullRefresh, SyncModesKnown.Incremental], CursorField = "modifiedTime" },
        ],
        Capabilities = new ConnectorCapabilities { Discovery = true, FullRefresh = true, Incremental = true },
        Permissions = ["See metadata of files in your Google Drive (not their contents)"],
        SetupSteps = Google.CommonSetup,
        Limitations =
        [
            "Metadata only: document text is not read.",
            "Only files visible to the consenting Google account are included.",
        ],
        DocumentationUrl = "https://developers.google.com/workspace/drive/api/guides/api-specific-auth",
    };

    public Task<ConnectionCheck> CheckAsync(ConnectorContext context, CancellationToken ct) => ProviderHttp.CheckAsync(async () =>
    {
        var about = await Google.Get(context, "https://www.googleapis.com/drive/v3/about?fields=user(displayName,emailAddress)", ct);
        var user = about.Json?["user"] as JsonObject;
        var scopes = Google.GrantedScopes(context);
        var warnings = scopes.Count > 0 && !scopes.Contains(MetadataScope)
            ? new List<string> { "Drive metadata access was not granted on the Google consent screen. Reconnect and allow it." }
            : [];
        return ConnectionCheck.Success($"{user.Str("displayName")} <{user.Str("emailAddress")}>", scopes, warnings);
    });

    public async Task<DiscoveryResult> DiscoverAsync(ConnectorContext context, CancellationToken ct)
    {
        var resources = new List<DiscoveredResource>
        {
            new("drive:my-drive", "My Drive", "drive", ResourceAccess.Available, Url: "https://drive.google.com/drive/my-drive"),
        };
        var limitations = new List<string> { "Metadata only: file contents are not read in this version." };
        var samples = new List<JsonObject>();

        string? pageToken = null;
        do
        {
            var page = await Google.Get(context, "https://www.googleapis.com/drive/v3/drives?pageSize=100" + (pageToken is null ? "" : $"&pageToken={Uri.EscapeDataString(pageToken)}"), ct);
            foreach (var drive in page.Json.Objects("drives"))
                resources.Add(new DiscoveredResource($"drive:{drive.Str("id")}", drive.Str("name") ?? "Shared drive", "shared_drive",
                    ResourceAccess.Available, ProviderId: drive.Str("id"), Url: $"https://drive.google.com/drive/folders/{drive.Str("id")}"));
            pageToken = page.Json.Str("nextPageToken");
        } while (pageToken is not null && resources.Count < 500);

        // A small sample of recent files gives a real schema without enumerating the drive.
        var files = await Google.Get(context, "https://www.googleapis.com/drive/v3/files?pageSize=25&orderBy=modifiedTime desc&fields=files(id,name,mimeType,modifiedTime,createdTime,owners(displayName),shared,size,parents,webViewLink)", ct);
        samples.AddRange(files.Json.Objects("files"));
        if (samples.Count == 0) limitations.Add("No files are visible to this account.");

        return new DiscoveryResult(resources, limitations, false,
            new Dictionary<string, IReadOnlyList<FieldSchema>> { ["file"] = SchemaInference.Infer(samples) });
    }

    // ---------- Sync ----------

    private const string FileFields = "nextPageToken,files(id,name,mimeType,description,starred,trashed,parents,webViewLink,iconLink,createdTime,modifiedTime,modifiedByMeTime,viewedByMeTime,owners(displayName,emailAddress),lastModifyingUser(displayName,emailAddress),shared,size,md5Checksum,driveId,version)";

    public IReadOnlyList<string> StreamsFor(string resourceType) => resourceType is "drive" or "shared_drive" ? ["files"] : [];

    public async IAsyncEnumerable<SyncMessage> ReadAsync(ConnectorContext context, SyncRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        var since = request.Cursor("files");
        var q = "trashed = false";
        if (since is not null) q += $" and modifiedTime >= '{since}'"; // inclusive: unchanged files are recognised by hash
        var scope = request.ResourceType == "shared_drive"
            ? $"corpora=drive&driveId={Uri.EscapeDataString(request.ProviderId ?? throw new ConnectorConfigurationException("The shared drive has no id."))}&includeItemsFromAllDrives=true&supportsAllDrives=true"
            : "corpora=user";

        string? pageToken = null;
        var newest = since;
        do
        {
            var page = await Google.Get(context,
                $"https://www.googleapis.com/drive/v3/files?{scope}&pageSize=200&orderBy=modifiedTime&q={Uri.EscapeDataString(q)}&fields={Uri.EscapeDataString(FileFields)}"
                + (pageToken is null ? "" : $"&pageToken={Uri.EscapeDataString(pageToken)}"), ct);
            foreach (var file in page.Json.Objects("files"))
            {
                newest = SyncHelpers.Later(newest, file.Str("modifiedTime"));
                yield return new RecordMessage(new SourceRecord("files", file.Str("id")!, file, file.Str("name"), file.Str("webViewLink"), file.Str("modifiedTime")));
            }
            if (newest is not null) yield return new StateMessage("files", newest);
            pageToken = page.Json.Str("nextPageToken");
        } while (pageToken is not null);
        if (!request.Incremental) yield return new CompleteMessage("files");
    }
}

public sealed partial class GoogleCalendarConnector : IConnector, ISyncSource, ICalendarWriter
{
    public const string ReadScope = "https://www.googleapis.com/auth/calendar.readonly";

    public ConnectorManifest Manifest { get; } = new()
    {
        Key = "google-calendar",
        Name = "Google Calendar",
        Version = "1.0.0",
        Category = "Scheduling",
        Publisher = "PRUDENCE",
        Summary = "Calendars and events, for meeting context and approved scheduling.",
        Description = "Reads calendars and events the consenting account can see. Creating events is an approved action " +
                      "that needs a separately granted scheduling scope; availability checks use free/busy only.",
        Auth = new AuthSpec { Kind = AuthKinds.OAuth2, OAuth = Google.OAuth, Scopes = ["openid", "email", ReadScope] },
        Resources =
        [
            new ResourceSpec { Key = "calendars", Name = "Calendars", Description = "Calendars with access role and time zone." },
            new ResourceSpec { Key = "events", Name = "Events", Description = "Events with attendees, times and status.", SyncModes = [SyncModesKnown.FullRefresh, SyncModesKnown.Incremental], CursorField = "updated" },
        ],
        Capabilities = new ConnectorCapabilities { Discovery = true, FullRefresh = true, Incremental = true, Write = true },
        Permissions = ["See events on calendars the account can access", "Create, update and cancel events — only with the separately granted scheduling scope (calendar.events) and an approved action plan"],
        SetupSteps = Google.CommonSetup,
        Limitations =
        [
            "Calendars shared as free/busy only expose busy blocks, not event details.",
            "The first sync reads events from the past year onward; recurring events are stored once, not per occurrence.",
            "Only calendars visible to the consenting Google account are included.",
        ],
        DocumentationUrl = "https://developers.google.com/workspace/calendar/api/auth",
    };

    public Task<ConnectionCheck> CheckAsync(ConnectorContext context, CancellationToken ct) => ProviderHttp.CheckAsync(async () =>
    {
        var primary = await Google.Get(context, "https://www.googleapis.com/calendar/v3/calendars/primary", ct);
        var scopes = Google.GrantedScopes(context);
        var warnings = scopes.Count > 0 && !scopes.Contains(ReadScope)
            ? new List<string> { "Calendar access was not granted on the Google consent screen. Reconnect and allow it." }
            : [];
        return ConnectionCheck.Success(primary.Json.Str("id") ?? "Google account", scopes, warnings);
    });

    public async Task<DiscoveryResult> DiscoverAsync(ConnectorContext context, CancellationToken ct)
    {
        var resources = new List<DiscoveredResource>();
        var samples = new List<JsonObject>();
        var limitations = new List<string>();
        string? pageToken = null;
        do
        {
            var page = await Google.Get(context, "https://www.googleapis.com/calendar/v3/users/me/calendarList?maxResults=250" + (pageToken is null ? "" : $"&pageToken={Uri.EscapeDataString(pageToken)}"), ct);
            foreach (var cal in page.Json.Objects("items"))
            {
                if (samples.Count < 25) samples.Add(cal);
                var role = cal.Str("accessRole");
                var freeBusy = role == "freeBusyReader";
                resources.Add(new DiscoveredResource($"calendar:{cal.Str("id")}", cal.Str("summaryOverride") ?? cal.Str("summary") ?? cal.Str("id")!,
                    cal.Bool("primary") == true ? "primary_calendar" : "calendar",
                    freeBusy ? ResourceAccess.Limited : ResourceAccess.Available,
                    ProviderId: cal.Str("id"),
                    LimitationReason: freeBusy ? "Shared as free/busy only: event details are not visible." : null));
            }
            pageToken = page.Json.Str("nextPageToken");
        } while (pageToken is not null && resources.Count < 1000);

        if (resources.Count == 0) limitations.Add("The account has no calendars in its list.");
        return new DiscoveryResult(resources, limitations, false,
            new Dictionary<string, IReadOnlyList<FieldSchema>> { ["calendar"] = SchemaInference.Infer(samples) });
    }

    // ---------- Sync ----------

    /// <summary>Events are read from this far back; later changes to older events still arrive through incremental syncs.</summary>
    public static readonly TimeSpan PastWindow = TimeSpan.FromDays(365);

    public IReadOnlyList<string> StreamsFor(string resourceType) => resourceType is "calendar" or "primary_calendar" ? ["events"] : [];

    public async IAsyncEnumerable<SyncMessage> ReadAsync(ConnectorContext context, SyncRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        var calendarId = request.ProviderId ?? throw new ConnectorConfigurationException("The calendar has no id.");
        var since = request.Cursor("events");
        var query = since is null
            ? $"timeMin={Uri.EscapeDataString(SyncHelpers.Iso(DateTimeOffset.UtcNow - PastWindow))}"
            : $"updatedMin={Uri.EscapeDataString(since)}&showDeleted=true";

        string? pageToken = null;
        var newest = since;
        do
        {
            var page = await Google.Get(context,
                $"https://www.googleapis.com/calendar/v3/calendars/{Uri.EscapeDataString(calendarId)}/events?maxResults=250&singleEvents=false&{query}"
                + (pageToken is null ? "" : $"&pageToken={Uri.EscapeDataString(pageToken)}"), ct);
            foreach (var ev in page.Json.Objects("items"))
            {
                newest = SyncHelpers.Later(newest, ev.Str("updated"));
                yield return new RecordMessage(new SourceRecord("events", ev.Str("id")!, ev, ev.Str("summary") ?? "(no title)", ev.Str("htmlLink"), ev.Str("updated"),
                    Deleted: ev.Str("status") == "cancelled"));
            }
            pageToken = page.Json.Str("nextPageToken");
        } while (pageToken is not null);

        // Events are not ordered by update time, so the checkpoint is written after the whole range is read.
        if (newest is not null) yield return new StateMessage("events", newest);
    }
}
