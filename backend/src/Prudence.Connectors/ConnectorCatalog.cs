using Prudence.Connectors.Airbyte;
using Prudence.Connectors.BuiltIn;
using Prudence.Connectors.Sdk;

namespace Prudence.Connectors;

/// <summary>Built-in connectors, and connectors that are not built (listed in the marketplace so their absence is explicit).</summary>
public sealed class ConnectorCatalog
{
    private readonly Dictionary<string, IConnector> _builtIn;

    public ConnectorCatalog(IEnumerable<IConnector>? connectors = null)
    {
        _builtIn = (connectors ?? Default()).ToDictionary(c => c.Manifest.Key, StringComparer.Ordinal);
        Planned = PlannedEntries();
    }

    public static IEnumerable<IConnector> Default() =>
    [
        new GitHubConnector(), new JiraConnector(), new SlackConnector(), new NotionConnector(),
        new GoogleDriveConnector(), new GoogleCalendarConnector(), new McpConnector(),
        new AirbyteDockerConnector(new AirbyteOptions(), new ProcessRunner()),
    ];

    public IReadOnlyCollection<IConnector> BuiltIn => _builtIn.Values;
    public IReadOnlyList<ConnectorManifest> Planned { get; }

    public IConnector? Find(string key) => _builtIn.GetValueOrDefault(key);

    private static List<ConnectorManifest> PlannedEntries()
    {
        ConnectorManifest P(string key, string name, string category, string summary, string auth, string note) => new()
        {
            Key = key,
            Name = name,
            Version = "0.0.0",
            Category = category,
            Publisher = "PRUDENCE",
            Summary = summary,
            Description = summary,
            Auth = new AuthSpec { Kind = auth },
            Capabilities = new ConnectorCapabilities { Discovery = true, FullRefresh = true },
            Availability = ConnectorAvailability.Planned,
            PlannedMilestone = null,
            AvailabilityNote = note,
        };

        // Not built: listed so people can see what PRUDENCE does not read natively. No native connector is scheduled; the
        // Airbyte runner can read most of these today where a deployment enables it.
        const string ViaAirbyte = "No native connector (not built in this release, and not scheduled). If your administrator has enabled the Airbyte runner, you can read it today with \"Airbyte source (Docker)\" and the matching airbyte/source-… image from the Airbyte connector catalogue.";
        return
        [
            P("gitlab", "GitLab", "Engineering", "Projects, merge requests, issues and pipelines.", AuthKinds.Bearer, ViaAirbyte),
            P("linear", "Linear", "Project management", "Issues, cycles and projects.", AuthKinds.ApiKey, ViaAirbyte),
            P("confluence", "Confluence", "Knowledge", "Spaces and pages.", AuthKinds.Basic, ViaAirbyte),
            P("microsoft-teams", "Microsoft Teams", "Communication", "Team channels and messages.", AuthKinds.OAuth2, ViaAirbyte),
            P("outlook", "Microsoft 365 Mail & Calendar", "Scheduling", "Calendars, events and mail metadata.", AuthKinds.OAuth2, ViaAirbyte),
            P("sharepoint", "SharePoint & OneDrive", "Knowledge", "Sites, libraries and file metadata.", AuthKinds.OAuth2, ViaAirbyte),
            P("google-sheets", "Google Sheets", "Knowledge", "Spreadsheet rows as tables.", AuthKinds.OAuth2, ViaAirbyte),
            P("dropbox", "Dropbox", "Knowledge", "File and folder metadata.", AuthKinds.OAuth2, ViaAirbyte),
            P("salesforce", "Salesforce", "Sales & CRM", "Accounts, opportunities, cases.", AuthKinds.OAuth2, ViaAirbyte),
            P("hubspot", "HubSpot", "Sales & CRM", "Contacts, companies, deals and tickets.", AuthKinds.OAuth2, ViaAirbyte),
            P("zoho-crm", "Zoho CRM", "Sales & CRM", "Leads, deals and accounts.", AuthKinds.OAuth2, ViaAirbyte),
            P("zendesk", "Zendesk Support", "Customer support", "Tickets, satisfaction ratings and SLAs.", AuthKinds.ApiKey, ViaAirbyte),
            P("shopify", "Shopify", "Commerce", "Orders, products, inventory and customers.", AuthKinds.ApiKey, ViaAirbyte),
            P("stripe", "Stripe", "Finance", "Charges, subscriptions, refunds and disputes.", AuthKinds.ApiKey, ViaAirbyte),
            P("discord", "Discord", "Communication", "Server channels and messages a bot can read.", AuthKinds.Bearer, ViaAirbyte),
            P("zoom", "Zoom", "Communication", "Meeting metadata and recordings list.", AuthKinds.OAuth2, ViaAirbyte),
            P("postgres", "PostgreSQL", "Databases", "Tables from an external PostgreSQL database (read-only role).", AuthKinds.Basic, ViaAirbyte),
            P("mysql", "MySQL", "Databases", "Tables from an external MySQL database (read-only role).", AuthKinds.Basic, ViaAirbyte),
            P("files", "CSV & file upload", "Files", "Upload CSV, JSON or Excel files as datasets.", AuthKinds.None, "Not built in this release. Files in Google Drive are read as metadata through the Google Drive connector."),
        ];
    }
}
