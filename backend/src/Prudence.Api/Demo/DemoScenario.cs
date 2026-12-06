using System.Globalization;
using System.Text.Json.Nodes;

namespace Prudence.Api.Demo;

public sealed record DemoResource(string Key, string Name, string Type, string? ProviderId, string? Url);

public sealed record DemoRecord(string ResourceKey, string Stream, string ExternalId, JsonObject Data, string Title, string? Url, string? UpdatedAt);

public sealed record DemoIntegration(string ConnectorKey, string DisplayName, JsonObject Config, IReadOnlyList<string> Scopes,
    List<DemoResource> Resources, List<DemoRecord> Records);

public sealed record DemoPerson(string Name, string Email, string Team, string Role, string JiraId, string GitHubLogin, string SlackId);

/// <summary>
/// The fictional "Shopping App" scenario of the made-up company Brightcart. Everything is generated here, with dates
/// relative to <c>now</c> and a fixed random seed, in the shapes the real provider APIs return, so that the ordinary
/// PRUDENCE pipeline (normalization, events, predictions, recommendations) processes it unchanged.
/// All host names end in <c>.demo.invalid</c>, a reserved name that never resolves.
/// </summary>
public sealed class DemoScenario
{
    public const string Company = "Brightcart";
    public const string Domain = "brightcart.demo.invalid";
    public const string JiraSite = "https://brightcart.demo.invalid";
    public const string ProjectKey = "SHOP";
    public const string Repository = "brightcart/shopping-app";
    public const string CalendarId = "shopping-app-team@brightcart.demo.invalid";
    public const string PaymentProvider = "Payrail";

    /// <summary>The story: sandbox credentials (SHOP-205) block the payment integration (SHOP-210), which blocks saved cards (SHOP-214).</summary>
    public const string CredentialsKey = "SHOP-205";
    public const string IntegrationKey = "SHOP-210";
    public const string SavedCardsKey = "SHOP-214";
    public const string RolloutKey = "SHOP-218";
    public const string RoundingKey = "SHOP-221";

    public static readonly IReadOnlyList<(string Name, string Description)> Teams =
    [
        ("Payments", "Payment provider integration, refunds and saved cards."),
        ("Checkout", "Cart, checkout flow and order confirmation."),
        ("Mobile", "iOS and Android apps."),
        ("Platform", "CI, infrastructure and observability."),
    ];

    public static readonly IReadOnlyList<DemoPerson> People =
    [
        P("Priya Nair", "Payments", "Payments lead"),
        P("Tomás Herrera", "Payments", "Engineer"),
        P("Aiko Tanaka", "Payments", "Engineer"),
        P("Daniel Okafor", "Checkout", "Checkout lead"),
        P("Sofia Rossi", "Checkout", "Engineer"),
        P("Liam Chen", "Checkout", "Engineer"),
        P("Grace Kim", "Mobile", "Mobile lead"),
        P("Mateo Silva", "Mobile", "Engineer"),
        P("Hannah Weber", "Platform", "Platform lead"),
        P("Omar Haddad", "Platform", "Engineer"),
        P("Elena Petrova", "Product", "Product manager"),
        P("Marcus Bell", "Management", "Engineering manager"),
    ];

    private static int _seq;
    private static DemoPerson P(string name, string team, string role)
    {
        var n = Interlocked.Increment(ref _seq);
        var ascii = name.ToLowerInvariant().Replace("á", "a").Replace("é", "e");
        var parts = ascii.Split(' ');
        return new DemoPerson(name, $"{parts[0]}.{parts[1]}@{Domain}", team, role,
            $"demo-acct-{n:00}", $"{parts[0]}-{parts[1]}", $"UDEMO{n:00}");
    }

    private static DemoPerson Person(string first) => People.First(p => p.Name.StartsWith(first, StringComparison.Ordinal));
    private static List<DemoPerson> TeamOf(string team) => People.Where(p => p.Team == team).ToList();

    private readonly DateTimeOffset _now;
    private readonly Random _rng = new(1207);

    public DemoScenario(DateTimeOffset now) => _now = new DateTimeOffset(now.UtcDateTime.Date.AddHours(now.UtcDateTime.Hour), TimeSpan.Zero);

    public DateOnly ReleaseDate => DateOnly.FromDateTime(_now.UtcDateTime.AddDays(14));

    public List<DemoIntegration> Build()
    {
        var issues = BuildIssues();
        return [Jira(issues), GitHub(issues), Slack(), Drive(), Calendar()];
    }

    // ---------- Time helpers ----------

    private DateTimeOffset DaysAgo(double days) => _now.AddDays(-days);
    private static string JiraTime(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'+0000'", CultureInfo.InvariantCulture);
    private static string Iso(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    private static string Date(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private double Uniform(double a, double b) => a + _rng.NextDouble() * (b - a);
    private double Normal() => Math.Sqrt(-2 * Math.Log(1 - _rng.NextDouble())) * Math.Cos(2 * Math.PI * _rng.NextDouble());
    private T Pick<T>(IReadOnlyList<T> items) => items[_rng.Next(items.Count)];
    /// <summary>A working-hours time on the same day.</summary>
    private DateTimeOffset WorkHours(DateTimeOffset t)
    {
        var d = t.UtcDateTime.Date;
        if (d.DayOfWeek == DayOfWeek.Saturday) d = d.AddDays(-1);
        if (d.DayOfWeek == DayOfWeek.Sunday) d = d.AddDays(-2);
        return new DateTimeOffset(d.AddHours(8 + _rng.Next(0, 9)).AddMinutes(_rng.Next(0, 60)), TimeSpan.Zero);
    }

    // ---------- Jira ----------

    private sealed class Issue
    {
        public int Number;
        public string Key => $"{ProjectKey}-{Number}";
        public string Id => (10000 + Number).ToString(CultureInfo.InvariantCulture);
        public string Summary = "";
        public string Type = "Story";
        public string Priority = "Medium";
        public string Area = "checkout";
        public int? Points;
        public DemoPerson? Assignee;
        public DemoPerson Reporter = null!;
        public DateTimeOffset Created;
        public DateTimeOffset Updated;
        public DateTimeOffset? Resolved;
        public string Status = "To Do";
        public string Resolution = "Done";
        public DateOnly? Due;
        public string? Description;
        public List<(string Field, string From, string To, DateTimeOffset At, DemoPerson By)> History = [];
        public List<(DemoPerson By, DateTimeOffset At, string Text)> Comments = [];
        public List<(string Direction, string Key)> Links = [];
        public bool Done => Status is "Done";
    }

    private static readonly Dictionary<string, (string Team, string[] Things)> Areas = new()
    {
        ["payments"] = ("Payments", ["refund API", "3-D Secure challenge flow", "payment webhooks", "card tokenization", "multi-currency payments", "payment retries", "invoice PDFs", "fraud score check", "payment method icons"]),
        ["checkout"] = ("Checkout", ["cart page", "promo code validation", "address autocomplete", "shipping options", "order confirmation email", "guest checkout", "tax calculation", "checkout analytics events", "gift messages"]),
        ["mobile"] = ("Mobile", ["iOS product gallery", "Android push notifications", "offline cart", "app deep links", "biometric login", "mobile search filters", "app rating prompt"]),
        ["platform"] = ("Platform", ["CI pipeline caching", "staging database refresh", "public API rate limiting", "log retention", "feature flag service", "autoscaling rules", "error budget alerts"]),
    };

    private static readonly Dictionary<string, string[]> Verbs = new()
    {
        ["Story"] = ["Implement", "Add", "Improve", "Support", "Redesign"],
        ["Bug"] = ["Fix crash in", "Fix wrong totals in", "Fix flaky tests for", "Fix timeout in", "Fix layout of"],
        ["Task"] = ["Refactor", "Upgrade dependencies for", "Document", "Add monitoring for", "Clean up"],
    };

    private List<Issue> BuildIssues()
    {
        var issues = new List<Issue>();
        var elena = Person("Elena");

        // Finished history: SHOP-1 … SHOP-190, created 36–182 days ago. Payments work tends to run late.
        var created = Enumerable.Range(0, 190).Select(_ => Uniform(36, 182)).OrderByDescending(d => d).ToList();
        for (var i = 0; i < created.Count; i++)
        {
            var issue = NewIssue(i + 1, WorkHours(DaysAgo(created[i])));
            var actual = Math.Max(0.4, (issue.Points ?? 2) * 1.3 * Math.Exp(0.45 * Normal()) * (issue.Area == "payments" ? 1.4 : 1) * (issue.Priority is "High" or "Highest" ? 0.85 : 1));
            var resolved = issue.Created.AddDays(actual);
            if (resolved > DaysAgo(1)) resolved = DaysAgo(Uniform(1, 4));
            if (resolved <= issue.Created) resolved = issue.Created.AddHours(6);
            Finish(issue, resolved);
            if (_rng.NextDouble() < 0.03) issue.Resolution = "Won't Do";
            issues.Add(issue);
        }

        // Recent work: SHOP-191 … SHOP-248, created over the last 35 days. Some small items are already done.
        var scenario = new HashSet<int> { 205, 210, 214, 218, 221 };
        for (var n = 191; n <= 248; n++)
        {
            var age = 35 - (n - 191) * (34.0 / 57);
            var issue = NewIssue(n, WorkHours(DaysAgo(age + (scenario.Contains(n) ? 0 : Uniform(-0.3, 0.3)))));
            if (issue.Created > _now.AddHours(-2)) issue.Created = _now.AddHours(-2);
            if (!scenario.Contains(n))
            {
                if (n % 4 == 1 && age > 5)
                {
                    issue.Points = Pick(new[] { 1, 2, 3 });
                    Finish(issue, issue.Created.AddDays(Math.Min(age - 1, Uniform(1, 4))));
                }
                else Open(issue, age);
            }
            issues.Add(issue);
        }
        Scenario(issues);
        return issues;

        Issue NewIssue(int number, DateTimeOffset at)
        {
            var area = Pick(new[] { "payments", "checkout", "checkout", "mobile", "mobile", "platform" });
            var type = _rng.NextDouble() switch { < 0.5 => "Story", < 0.8 => "Bug", _ => "Task" };
            var team = TeamOf(Areas[area].Team);
            var issue = new Issue
            {
                Number = number, Area = area, Type = type, Created = at, Updated = at,
                Summary = $"{Pick(Verbs[type])} {Pick(Areas[area].Things)}",
                Priority = _rng.NextDouble() switch { < 0.05 => "Highest", < 0.25 => "High", < 0.85 => "Medium", _ => "Low" },
                Points = type == "Bug" && _rng.NextDouble() < 0.4 ? null : Pick(new[] { 1, 2, 3, 3, 5, 5, 8 }),
                Assignee = Pick(team),
                Reporter = type == "Story" ? elena : Pick(team),
            };
            if (_rng.NextDouble() < 0.75)
                issue.Due = DateOnly.FromDateTime(at.UtcDateTime.AddDays(Math.Ceiling((issue.Points ?? 2) * 1.6 + 2)));
            return issue;
        }

        void Finish(Issue issue, DateTimeOffset resolved)
        {
            var span = resolved - issue.Created;
            var start = issue.Created + span * Uniform(0.05, 0.3);
            var review = issue.Created + span * Uniform(0.7, 0.9);
            issue.History.Add(("status", "To Do", "In Progress", start, issue.Assignee!));
            issue.History.Add(("status", "In Progress", "In Review", review, issue.Assignee!));
            issue.History.Add(("status", "In Review", "Done", resolved, issue.Assignee!));
            issue.Status = "Done";
            issue.Resolved = resolved;
            issue.Updated = resolved;
        }

        void Open(Issue issue, double age)
        {
            var roll = _rng.NextDouble();
            if (roll < 0.35 && age > 2)
            {
                var start = issue.Created.AddDays(Uniform(0.5, Math.Min(age - 0.5, 6)));
                issue.History.Add(("status", "To Do", "In Progress", start, issue.Assignee!));
                issue.Status = "In Progress";
                issue.Updated = start;
                if (roll < 0.1)
                {
                    var review = start.AddDays(Uniform(0.2, Math.Max(0.3, (_now - start).TotalDays - 0.2)));
                    issue.History.Add(("status", "In Progress", "In Review", review, issue.Assignee!));
                    issue.Status = "In Review";
                    issue.Updated = review;
                }
            }
            // Open work is due comfortably later, so only the scenario's items raise deadline events.
            issue.Due = _rng.NextDouble() < 0.6 ? DateOnly.FromDateTime(_now.UtcDateTime.AddDays(_rng.Next(6, 30))) : null;
            if (issue.Priority == "Highest") issue.Priority = "High";
        }
    }

    private void Scenario(List<Issue> issues)
    {
        var priya = Person("Priya"); var tomas = Person("Tomás"); var aiko = Person("Aiko"); var sofia = Person("Sofia");
        var liam = Person("Liam"); var elena = Person("Elena"); var marcus = Person("Marcus");
        Issue Get(string key) => issues.Single(i => i.Key == key);

        var creds = Get(CredentialsKey);
        creds.Summary = $"Obtain PCI sandbox credentials from {PaymentProvider}";
        creds.Area = "payments"; creds.Type = "Task"; creds.Priority = "High"; creds.Points = 2;
        creds.Assignee = tomas; creds.Reporter = priya;
        creds.Due = DateOnly.FromDateTime(_now.UtcDateTime.AddDays(-2));
        creds.Description = $"{PaymentProvider} issues sandbox credentials only after it receives our signed PCI self-assessment (SAQ). The sandbox is required to run end-to-end payment tests for {IntegrationKey}.";
        creds.History = [("status", "To Do", "In Progress", DaysAgo(24), tomas)];
        creds.Status = "In Progress";
        creds.Comments =
        [
            (tomas, DaysAgo(22), $"Requested sandbox access from {PaymentProvider} support (their ticket PR-44821). They need our signed PCI SAQ first."),
            (priya, DaysAgo(9), $"Compliance signed the SAQ on Monday; Tomás re-sent it to {PaymentProvider}."),
            (tomas, DaysAgo(3), $"{PaymentProvider} says provisioning takes 5–7 business days. No firmer date. Escalated through our account manager."),
        ];
        creds.Links = [("outward", IntegrationKey)];
        creds.Updated = DaysAgo(3);

        var integration = Get(IntegrationKey);
        integration.Summary = "Payment provider integration: card authorization and capture";
        integration.Area = "payments"; integration.Type = "Story"; integration.Priority = "Highest"; integration.Points = 8;
        integration.Assignee = priya; integration.Reporter = elena;
        integration.Due = DateOnly.FromDateTime(_now.UtcDateTime.AddDays(6));
        integration.Description = $"Integrate {PaymentProvider} for card authorization and capture behind the payments.payrail flag. Requirements: \"Payments integration — requirements\" in Drive. Go-live gate: end-to-end tests pass in the {PaymentProvider} sandbox.";
        integration.History = [("status", "To Do", "In Progress", DaysAgo(21), priya), ("status", "In Progress", "Blocked", DaysAgo(11), priya)];
        integration.Status = "Blocked";
        integration.Comments =
        [
            (priya, DaysAgo(12), $"Authorization and capture are implemented behind the flag; the pull request is open. End-to-end tests need {PaymentProvider} sandbox credentials ({CredentialsKey})."),
            (aiko, DaysAgo(5), $"Without the sandbox we can't certify the 3-D Secure flows. This puts the Checkout v2 date at risk."),
        ];
        integration.Links = [("inward", CredentialsKey), ("outward", SavedCardsKey)];
        integration.Updated = DaysAgo(5);

        var saved = Get(SavedCardsKey);
        saved.Summary = "Checkout with saved cards";
        saved.Area = "payments"; saved.Type = "Story"; saved.Priority = "High"; saved.Points = 5;
        saved.Assignee = sofia; saved.Reporter = elena;
        saved.Due = DateOnly.FromDateTime(_now.UtcDateTime.AddDays(12));
        saved.Description = $"Let returning customers pay with a saved card. Needs card tokenization from {IntegrationKey}. Part of the Checkout v2 release.";
        saved.History = []; saved.Status = "To Do";
        saved.Comments = [(sofia, DaysAgo(4), $"Can't start the saved-cards UI until tokenization from {IntegrationKey} lands.")];
        saved.Links = [("inward", IntegrationKey)];
        saved.Updated = DaysAgo(4);

        var rollout = Get(RolloutKey);
        rollout.Summary = "Roll out Checkout v2 to 10% of customers";
        rollout.Area = "checkout"; rollout.Type = "Task"; rollout.Priority = "High"; rollout.Points = 3;
        rollout.Assignee = null; rollout.Reporter = marcus;
        rollout.Due = ReleaseDate;
        rollout.Description = "Enable Checkout v2 for 10% of customers behind the checkout.v2 flag and watch conversion and error rates for 48 hours.";
        rollout.History = []; rollout.Status = "To Do";
        rollout.Updated = rollout.Created;

        var rounding = Get(RoundingKey);
        rounding.Summary = "Cart total rounding error for multi-currency orders";
        rounding.Area = "checkout"; rounding.Type = "Bug"; rounding.Priority = "High"; rounding.Points = 2;
        rounding.Assignee = liam; rounding.Reporter = elena;
        rounding.Due = DateOnly.FromDateTime(_now.UtcDateTime.AddDays(8));
        rounding.History =
        [
            ("status", "To Do", "In Progress", DaysAgo(12), liam),
            ("status", "In Progress", "Done", DaysAgo(5), liam),
            ("status", "Done", "Reopened", DaysAgo(2), elena),
        ];
        rounding.Status = "Reopened";
        rounding.Comments = [(elena, DaysAgo(2), "Still one cent off for JPY → EUR conversions in staging. Reopening.")];
        rounding.Updated = DaysAgo(2);
    }

    private static JsonObject JiraUser(DemoPerson p) => new()
    {
        ["accountId"] = p.JiraId, ["displayName"] = p.Name, ["emailAddress"] = p.Email, ["active"] = true,
    };

    private static JsonObject Status(string name) => DemoSandboxHandler.JiraStatus(name);

    private static JsonObject Adf(string text) => Prudence.Connectors.BuiltIn.JiraConnector.Adf(text);

    private DemoIntegration Jira(List<Issue> issues)
    {
        var byKey = issues.ToDictionary(i => i.Key);
        var records = new List<DemoRecord>();
        var resource = $"project:{ProjectKey}";
        var project = new JsonObject
        {
            ["id"] = "10500", ["key"] = ProjectKey, ["name"] = "Shopping App", ["projectTypeKey"] = "software",
            ["description"] = "Brightcart's customer shopping app: web checkout, payments and mobile apps. (Fictional demo project.)",
            ["lead"] = JiraUser(Person("Marcus")),
        };
        records.Add(new DemoRecord(resource, "project", "10500", project, $"Shopping App ({ProjectKey})", $"{JiraSite}/browse/{ProjectKey}", null));

        foreach (var i in issues)
        {
            var fields = new JsonObject
            {
                ["summary"] = i.Summary,
                ["status"] = Status(i.Status),
                ["issuetype"] = new JsonObject { ["name"] = i.Type },
                ["priority"] = new JsonObject { ["name"] = i.Priority },
                ["labels"] = new JsonArray(i.Area),
                ["created"] = JiraTime(i.Created),
                ["updated"] = JiraTime(i.Updated),
                ["resolutiondate"] = i.Resolved is { } r ? JiraTime(r) : null,
                ["resolution"] = i.Done ? new JsonObject { ["name"] = i.Resolution } : null,
                ["duedate"] = i.Due?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["customfield_10016"] = i.Points,
                ["project"] = new JsonObject { ["id"] = "10500", ["key"] = ProjectKey, ["name"] = "Shopping App" },
                ["reporter"] = JiraUser(i.Reporter),
                ["assignee"] = i.Assignee is { } a ? JiraUser(a) : null,
                ["description"] = i.Description is { } d ? Adf(d) : null,
                ["components"] = new JsonArray(new JsonObject { ["name"] = Areas[i.Area].Team }),
                ["comment"] = new JsonObject
                {
                    ["comments"] = new JsonArray(i.Comments.Select((c, n) => (JsonNode)new JsonObject
                    {
                        ["id"] = $"{i.Id}{n}", ["author"] = JiraUser(c.By), ["body"] = Adf(c.Text), ["created"] = JiraTime(c.At), ["updated"] = JiraTime(c.At),
                    }).ToArray()),
                },
                ["issuelinks"] = new JsonArray(i.Links.Select((l, n) => (JsonNode)new JsonObject
                {
                    ["id"] = $"{i.Id}{n}",
                    ["type"] = new JsonObject { ["name"] = "Blocks", ["inward"] = "is blocked by", ["outward"] = "blocks" },
                    [l.Direction == "inward" ? "inwardIssue" : "outwardIssue"] = new JsonObject
                    {
                        ["id"] = byKey[l.Key].Id, ["key"] = l.Key,
                        ["fields"] = new JsonObject { ["summary"] = byKey[l.Key].Summary, ["status"] = Status(byKey[l.Key].Status) },
                    },
                }).ToArray()),
            };
            var data = new JsonObject
            {
                ["id"] = i.Id,
                ["key"] = i.Key,
                ["self"] = $"{JiraSite}/rest/api/3/issue/{i.Id}",
                ["fields"] = fields,
                ["changelog"] = new JsonObject
                {
                    ["histories"] = new JsonArray(i.History.Select((h, n) => (JsonNode)new JsonObject
                    {
                        ["id"] = $"{i.Id}{n}",
                        ["created"] = JiraTime(h.At),
                        ["author"] = JiraUser(h.By),
                        ["items"] = new JsonArray(new JsonObject { ["field"] = h.Field, ["fieldtype"] = "jira", ["fromString"] = h.From, ["toString"] = h.To }),
                    }).ToArray()),
                },
            };
            records.Add(new DemoRecord(resource, "issues", i.Id, data, $"{i.Key} {i.Summary}", $"{JiraSite}/browse/{i.Key}", JiraTime(i.Updated)));
        }
        return new DemoIntegration("jira", "Jira — Brightcart (demo)", new JsonObject { ["siteUrl"] = JiraSite }, ["demo sandbox"],
            [new DemoResource(resource, $"Shopping App ({ProjectKey})", "project", "10500", $"{JiraSite}/browse/{ProjectKey}")], records);
    }

    // ---------- GitHub ----------

    private static JsonObject GitHubUser(DemoPerson p) => new()
    {
        ["login"] = p.GitHubLogin, ["id"] = 900000 + int.Parse(p.SlackId[5..], CultureInfo.InvariantCulture), ["type"] = "User",
        ["html_url"] = $"https://github.demo.invalid/{p.GitHubLogin}",
    };

    private DemoIntegration GitHub(List<Issue> issues)
    {
        const string base_ = "https://github.demo.invalid/" + Repository;
        var resource = $"repo:{Repository}";
        var records = new List<DemoRecord>
        {
            new(resource, "repository", "77001", new JsonObject
            {
                ["id"] = 77001, ["full_name"] = Repository, ["name"] = "shopping-app", ["private"] = true, ["visibility"] = "private",
                ["description"] = "Brightcart Shopping App: web checkout, payments and API (fictional demo repository)",
                ["language"] = "TypeScript", ["default_branch"] = "main", ["html_url"] = base_,
                ["created_at"] = Iso(DaysAgo(400)), ["updated_at"] = Iso(DaysAgo(1)), ["pushed_at"] = Iso(DaysAgo(1)),
            }, Repository, base_, Iso(DaysAgo(1))),
        };

        // Items in creation order share one number sequence, as on GitHub.
        var items = new List<(DateTimeOffset Created, Action<int> Emit)>();
        var done = issues.Where(i => i.Done && i.Assignee is not null && i.Area != "mobile" && i.Resolution == "Done").ToList();
        foreach (var i in done.Where((_, n) => n % 2 == 0))
        {
            var opened = i.History.FirstOrDefault(h => h.To == "In Review").At;
            if (opened == default) opened = i.Resolved!.Value.AddHours(-20);
            var merged = i.Resolved!.Value.AddHours(-Uniform(1, 6));
            if (merged <= opened) merged = opened.AddHours(2);
            var item = i;
            items.Add((opened, n =>
            {
                var pr = PullRequest(n, $"{item.Key}: {item.Summary}", $"Implements {item.Key}.\n\nTested locally and on staging.", item.Assignee!, opened, merged, merged, merged);
                records.Add(new DemoRecord(resource, "pull_requests", pr["id"]!.ToString(), pr, $"#{n} {pr.Str("title")}", pr.Str("html_url"), pr.Str("updated_at")));
                var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes($"{item.Key}:{n}")));
                var commit = new JsonObject
                {
                    ["sha"] = sha, ["html_url"] = $"{base_}/commit/{sha}",
                    ["commit"] = new JsonObject
                    {
                        ["message"] = $"{item.Key}: {item.Summary} (#{n})",
                        ["author"] = new JsonObject { ["name"] = item.Assignee!.Name, ["email"] = item.Assignee.Email, ["date"] = Iso(merged) },
                        ["committer"] = new JsonObject { ["name"] = "GitHub", ["email"] = "noreply@github.demo.invalid", ["date"] = Iso(merged) },
                    },
                    ["author"] = GitHubUser(item.Assignee),
                    ["parents"] = new JsonArray(new JsonObject { ["sha"] = "0" }),
                };
                records.Add(new DemoRecord(resource, "commits", sha, commit, $"{item.Key}: {item.Summary}", commit.Str("html_url"), Iso(merged)));
            }));
        }
        // Bug reports filed on GitHub by support, closed after a few days.
        string[] reports = ["Checkout button unresponsive on Safari 17", "Order email shows wrong currency symbol", "Promo code field accepts spaces", "Product images blurry on retina screens", "Address form loses state on back navigation", "Cart badge count off after removing item"];
        foreach (var (title, n) in reports.Select((t, n) => (t, n)))
        {
            var opened = WorkHours(DaysAgo(150 - n * 22));
            var closed = opened.AddDays(Uniform(1, 6));
            var reporter = Person("Daniel");
            items.Add((opened, num =>
            {
                var issue = GitHubIssue(num, title, "Reported by customer support. Steps to reproduce are in the support ticket.", reporter, Pick(TeamOf("Checkout")), opened, closed);
                records.Add(new DemoRecord(resource, "issues", issue["id"]!.ToString(), issue, $"#{num} {title}", issue.Str("html_url"), issue.Str("updated_at")));
            }));
        }

        // The scenario's pull request: open, waiting for review and untouched for 9 days.
        var priya = Person("Priya");
        var prOpened = DaysAgo(17);
        items.Add((prOpened, n =>
        {
            PaymentsPullRequest = n;
            var pr = PullRequest(n, $"{IntegrationKey}: {PaymentProvider} card authorization and capture",
                $"Adds the {PaymentProvider} client with authorization and capture behind the `payments.payrail` flag.\n\nRelates to {IntegrationKey}. End-to-end tests are skipped until sandbox credentials arrive ({CredentialsKey}).\n\nRequirements: Payments integration — requirements (Drive).",
                priya, prOpened, DaysAgo(9), null, null, comments: 2);
            records.Add(new DemoRecord(resource, "pull_requests", pr["id"]!.ToString(), pr, $"#{n} {pr.Str("title")}", pr.Str("html_url"), pr.Str("updated_at")));
        }));
        // Recent, active pull requests for other open work.
        foreach (var i in issues.Where(i => i.Status == "In Review").Take(3))
        {
            var opened = i.History.Last().At;
            var item = i;
            items.Add((opened, n =>
            {
                var pr = PullRequest(n, $"{item.Key}: {item.Summary}", $"Implements {item.Key}.", item.Assignee!, opened, DaysAgo(Uniform(0.1, 1.5)), null, null, comments: 1);
                records.Add(new DemoRecord(resource, "pull_requests", pr["id"]!.ToString(), pr, $"#{n} {pr.Str("title")}", pr.Str("html_url"), pr.Str("updated_at")));
            }));
        }

        var number = 40; // earlier history of the repository is outside the synced window
        foreach (var (_, emit) in items.OrderBy(x => x.Created)) emit(++number);

        return new DemoIntegration("github", "GitHub — brightcart (demo)", new JsonObject(), ["demo sandbox"],
            [new DemoResource(resource, Repository, "repository", "77001", base_)], records);

        JsonObject PullRequest(int n, string title, string body, DemoPerson author, DateTimeOffset created, DateTimeOffset updated, DateTimeOffset? closed, DateTimeOffset? merged, int comments = 0) => new()
        {
            ["id"] = 5_000_000 + n, ["number"] = n, ["title"] = title, ["body"] = body,
            ["state"] = closed is null ? "open" : "closed", ["state_reason"] = null,
            ["html_url"] = $"{base_}/pull/{n}",
            ["user"] = GitHubUser(author), ["assignees"] = new JsonArray(GitHubUser(author)), ["labels"] = new JsonArray(),
            ["comments"] = comments, ["draft"] = false,
            ["created_at"] = Iso(created), ["updated_at"] = Iso(updated), ["closed_at"] = closed is { } c ? Iso(c) : null,
            ["pull_request"] = new JsonObject { ["html_url"] = $"{base_}/pull/{n}", ["merged_at"] = merged is { } m ? Iso(m) : null },
        };

        JsonObject GitHubIssue(int n, string title, string body, DemoPerson author, DemoPerson assignee, DateTimeOffset created, DateTimeOffset closed) => new()
        {
            ["id"] = 6_000_000 + n, ["number"] = n, ["title"] = title, ["body"] = body,
            ["state"] = "closed", ["state_reason"] = "completed",
            ["html_url"] = $"{base_}/issues/{n}",
            ["user"] = GitHubUser(author), ["assignees"] = new JsonArray(GitHubUser(assignee)), ["labels"] = new JsonArray(new JsonObject { ["name"] = "bug" }),
            ["comments"] = 2, ["created_at"] = Iso(created), ["updated_at"] = Iso(closed), ["closed_at"] = Iso(closed),
        };
    }

    /// <summary>Number of the scenario's payments pull request (set while generating GitHub data).</summary>
    public int PaymentsPullRequest { get; private set; }

    // ---------- Slack ----------

    private DemoIntegration Slack()
    {
        var pr = PaymentsPullRequest;
        var channels = new (string Id, string Name, string Topic)[]
        {
            ("CDEMOPAY", "#payments", "Payments team"),
            ("CDEMODEV", "#shopping-app-dev", "Shopping App engineering"),
            ("CDEMOREL", "#checkout-v2-release", "Checkout v2 release coordination"),
        };
        var messages = new List<(string Channel, double DaysAgo, string Who, string Text)>
        {
            ("CDEMOPAY", 22, "Priya", $"Kicked off the {PaymentProvider} integration ({IntegrationKey}). Authorization and capture first; refunds reuse what we built last quarter."),
            ("CDEMOPAY", 21.5, "Tomás", $"{PaymentProvider} wants our signed PCI SAQ before they issue sandbox credentials. Tracking it in {CredentialsKey}."),
            ("CDEMOPAY", 12, "Priya", $"PR #{pr} is up for {IntegrationKey}. End-to-end tests are skipped until we get the {PaymentProvider} sandbox."),
            ("CDEMOPAY", 11, "Priya", $"Moving {IntegrationKey} to Blocked: we are stuck on sandbox credentials ({CredentialsKey})."),
            ("CDEMOPAY", 9, "Tomás", $"Compliance signed the SAQ and I re-sent it to {PaymentProvider}. Their support says 5–7 business days."),
            ("CDEMOPAY", 5, "Aiko", $"Without the sandbox we can't certify 3-D Secure. If {IntegrationKey} slips, {SavedCardsKey} (saved cards) slips with it."),
            ("CDEMOPAY", 3, "Tomás", $"Still no credentials from {PaymentProvider}. I escalated through our account manager."),
            ("CDEMOPAY", 1, "Priya", $"Could someone review PR #{pr}? It has been waiting for over a week. The code can be reviewed even though the end-to-end tests have to wait."),
            ("CDEMODEV", 20, "Hannah", "CI is green again after the dependency cache fix. Builds are about 4 minutes faster."),
            ("CDEMODEV", 15, "Grace", "Mobile build 4.12 is submitted for review on both stores."),
            ("CDEMODEV", 13, "Daniel", $"Reminder: code freeze for Checkout v2 is {ReleaseDate.AddDays(-3):MMMM d}."),
            ("CDEMODEV", 8, "Omar", "Staging database refresh is done. Test accounts were recreated."),
            ("CDEMODEV", 6, "Liam", $"Fix for the rounding bug ({RoundingKey}) is merged."),
            ("CDEMODEV", 2, "Elena", $"{RoundingKey} is back: JPY → EUR totals are still one cent off in staging. Reopening it."),
            ("CDEMODEV", 0.5, "Sofia", "Pairing with Liam on the currency rounding this afternoon."),
            ("CDEMOREL", 18, "Elena", $"Checkout v2 release review is on {ReleaseDate.AddDays(-1):MMMM d}. Critical path: {CredentialsKey} → {IntegrationKey} → {SavedCardsKey}. Requirements are in Drive."),
            ("CDEMOREL", 6, "Marcus", $"Who owns the 10% rollout ({RolloutKey})? It is still unassigned."),
            ("CDEMOREL", 4, "Daniel", "I updated the release plan in Drive. Payments is the main risk."),
        };
        var records = new List<DemoRecord>();
        var resources = channels.Select(c => new DemoResource($"channel:{c.Id}", c.Name, "channel", c.Id, $"https://brightcart.slack.demo.invalid/archives/{c.Id}")).ToList();
        foreach (var (channel, days, who, text) in messages)
        {
            var p = Person(who);
            var at = days < 1 ? _now.AddHours(-days * 24) : WorkHours(DaysAgo(days));
            var ts = $"{at.ToUnixTimeSeconds()}.{_rng.Next(100000, 999999)}";
            var data = new JsonObject
            {
                ["type"] = "message", ["ts"] = ts, ["user"] = p.SlackId, ["text"] = text,
                ["user_profile"] = new JsonObject { ["real_name"] = p.Name, ["display_name"] = p.Name.Split(' ')[0], ["name"] = p.GitHubLogin },
            };
            var url = $"https://brightcart.slack.demo.invalid/archives/{channel}/p{ts.Replace(".", "")}";
            records.Add(new DemoRecord($"channel:{channel}", "messages", ts, data, text.Length > 80 ? text[..80] : text, url, ts));
        }
        foreach (var p in People)
        {
            var user = new JsonObject
            {
                ["id"] = p.SlackId, ["name"] = p.GitHubLogin, ["real_name"] = p.Name, ["is_bot"] = false, ["deleted"] = false,
                ["profile"] = new JsonObject { ["email"] = p.Email, ["real_name"] = p.Name, ["display_name"] = p.Name.Split(' ')[0], ["title"] = p.Role },
            };
            records.Add(new DemoRecord("workspace:members", "users", p.SlackId, user, p.Name, null, null));
        }
        resources.Add(new DemoResource("workspace:members", "Workspace members", "workspace_members", null, null));
        return new DemoIntegration("slack", "Slack — Brightcart (demo)", new JsonObject(), ["demo sandbox"], resources, records);
    }

    // ---------- Google Drive ----------

    private DemoIntegration Drive()
    {
        var folder = "demo-folder-shopping-app";
        var docs = new (string Id, string Name, string Owner, double ModifiedDaysAgo, double CreatedDaysAgo, string Description)[]
        {
            ("demo-doc-prd", "Payments integration — requirements", "Elena", 10, 40,
                $"Requirements for card payments through {PaymentProvider}. Scope: authorization and capture ({IntegrationKey}), refunds, saved cards ({SavedCardsKey}). " +
                $"Dependency: PCI sandbox credentials from {PaymentProvider} ({CredentialsKey}). Go-live gate: end-to-end tests, including 3-D Secure, pass in the {PaymentProvider} sandbox."),
            ("demo-doc-release", "Checkout v2 — release plan", "Daniel", 4, 30,
                $"Target: 10% rollout on {ReleaseDate:MMMM d} ({RolloutKey}). Critical path: {CredentialsKey} → {IntegrationKey} → {SavedCardsKey}. " +
                "Main risk: payment provider sandbox access. Fallback: ship Checkout v2 without saved cards and add them in the next release."),
            ("demo-doc-onboarding", $"{PaymentProvider} onboarding checklist", "Tomás", 9, 26,
                $"1. Sign PCI SAQ (done). 2. Request sandbox credentials ({CredentialsKey}, waiting). 3. Configure webhooks. 4. Certify 3-D Secure. 5. Request production keys."),
            ("demo-doc-roadmap", "Engineering roadmap — next two quarters", "Marcus", 25, 70, "Checkout v2 with new payment provider; mobile offline cart; platform cost reduction."),
            ("demo-doc-architecture", "Shopping App architecture overview", "Hannah", 60, 200, "Services, data stores and deployment of the Shopping App."),
            ("demo-doc-incident", "Incident review — checkout latency", "Hannah", 45, 47, "Checkout latency rose for 40 minutes after a cache misconfiguration. Actions: alert on p95 latency; add a cache warm-up step."),
            ("demo-doc-mobile", "Mobile app 4.12 release notes", "Grace", 15, 18, "Offline cart beta, faster product gallery, bug fixes."),
        };
        var records = new List<DemoRecord>
        {
            new("drive:my-drive", "files", folder, new JsonObject
            {
                ["id"] = folder, ["name"] = "Shopping App", ["mimeType"] = "application/vnd.google-apps.folder",
                ["createdTime"] = Iso(DaysAgo(300)), ["modifiedTime"] = Iso(DaysAgo(4)),
                ["webViewLink"] = $"https://drive.demo.invalid/drive/folders/{folder}",
                ["owners"] = new JsonArray(GoogleUser(Person("Marcus"))), ["shared"] = true,
            }, "Shopping App", $"https://drive.demo.invalid/drive/folders/{folder}", Iso(DaysAgo(4))),
        };
        foreach (var d in docs)
        {
            var owner = Person(d.Owner);
            var url = $"https://docs.demo.invalid/document/d/{d.Id}/edit";
            var file = new JsonObject
            {
                ["id"] = d.Id, ["name"] = d.Name, ["mimeType"] = "application/vnd.google-apps.document", ["description"] = d.Description,
                ["createdTime"] = Iso(DaysAgo(d.CreatedDaysAgo)), ["modifiedTime"] = Iso(WorkHours(DaysAgo(d.ModifiedDaysAgo))),
                ["webViewLink"] = url, ["parents"] = new JsonArray(folder), ["shared"] = true,
                ["owners"] = new JsonArray(GoogleUser(owner)), ["lastModifyingUser"] = GoogleUser(owner),
            };
            records.Add(new DemoRecord("drive:my-drive", "files", d.Id, file, d.Name, url, file.Str("modifiedTime")));
        }
        return new DemoIntegration("google-drive", "Google Drive — Brightcart (demo)", new JsonObject(),
            ["https://www.googleapis.com/auth/drive.metadata.readonly"],
            [new DemoResource("drive:my-drive", "My Drive", "drive", "root", "https://drive.demo.invalid/drive/my-drive")], records);
    }

    private static JsonObject GoogleUser(DemoPerson p) => new() { ["displayName"] = p.Name, ["emailAddress"] = p.Email };

    // ---------- Google Calendar ----------

    private DemoIntegration Calendar()
    {
        var records = new List<DemoRecord>();
        var engineers = People.Where(p => p.Team is "Payments" or "Checkout" or "Mobile" or "Platform").ToList();
        void Add(string id, string title, DateTimeOffset start, TimeSpan length, DemoPerson organizer, IEnumerable<DemoPerson> attendees, string? description = null, string? recurring = null)
        {
            var ev = new JsonObject
            {
                ["id"] = id, ["status"] = "confirmed", ["summary"] = title, ["description"] = description,
                ["htmlLink"] = $"https://calendar.demo.invalid/event?eid={id}",
                ["created"] = Iso(start.AddDays(-14)), ["updated"] = Iso(start.AddDays(-7) < _now ? start.AddDays(-7) : _now.AddDays(-1)),
                ["start"] = new JsonObject { ["dateTime"] = Iso(start), ["timeZone"] = "UTC" },
                ["end"] = new JsonObject { ["dateTime"] = Iso(start + length), ["timeZone"] = "UTC" },
                ["organizer"] = new JsonObject { ["email"] = organizer.Email, ["displayName"] = organizer.Name },
                ["attendees"] = new JsonArray(attendees.Select(a => (JsonNode)new JsonObject { ["email"] = a.Email, ["displayName"] = a.Name, ["responseStatus"] = "accepted" }).ToArray()),
            };
            if (recurring is not null) ev["recurringEventId"] = recurring;
            records.Add(new DemoRecord($"calendar:{CalendarId}", "events", id, ev, title, ev.Str("htmlLink"), ev.Str("updated")));
        }

        var day0 = _now.UtcDateTime.Date;
        for (var d = -10; d <= 21; d++)
        {
            var day = day0.AddDays(d);
            if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            Add($"demostandup{day:yyyyMMdd}", "Shopping App stand-up", new DateTimeOffset(day.AddHours(9).AddMinutes(30), TimeSpan.Zero), TimeSpan.FromMinutes(15),
                Person("Marcus"), engineers, recurring: "demostandup");
        }
        DateTimeOffset At(int days, int hour) { var d = day0.AddDays(days); while (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) d = d.AddDays(1); return new DateTimeOffset(d.AddHours(hour), TimeSpan.Zero); }
        var payments = TeamOf("Payments");
        Add("demovendorsync1", $"{PaymentProvider} vendor sync", At(-6, 14), TimeSpan.FromMinutes(30), Person("Priya"), [Person("Tomás"), Person("Marcus")],
            $"Agenda: sandbox credentials ({CredentialsKey}), certification timeline.");
        Add("demoplanning1", "Sprint planning", At(-8, 10), TimeSpan.FromHours(2), Person("Marcus"), engineers.Append(Person("Elena")));
        Add("demoplanning2", "Sprint planning", At(6, 10), TimeSpan.FromHours(2), Person("Marcus"), engineers.Append(Person("Elena")));
        Add("demoreview1", "Checkout v2 release review", At(13, 15), TimeSpan.FromHours(1), Person("Elena"),
            [Person("Marcus"), Person("Daniel"), Person("Priya"), Person("Sofia")], $"Go/no-go input for the {ReleaseDate:MMMM d} rollout ({RolloutKey}). Critical path: {CredentialsKey} → {IntegrationKey} → {SavedCardsKey}.");
        Add("demoarch1", "Payments architecture review", At(2, 13), TimeSpan.FromHours(1), Person("Priya"), payments.Append(Person("Hannah")));
        Add("demointerviews1", "Interview panel", At(3, 11), TimeSpan.FromHours(3), Person("Marcus"), [Person("Priya"), Person("Daniel")]);
        Add("demotraining1", "Security training", At(4, 13), TimeSpan.FromHours(2), Person("Hannah"), People.Where(p => p.Team is "Payments" or "Platform"));
        Add("demooncall1", "On-call handover", At(1, 16), TimeSpan.FromMinutes(30), Person("Omar"), [Person("Hannah"), Person("Omar")]);

        return new DemoIntegration("google-calendar", "Google Calendar — Brightcart (demo)", new JsonObject(),
            ["https://www.googleapis.com/auth/calendar.readonly", Prudence.Connectors.BuiltIn.GoogleCalendarConnector.EventsScope],
            [new DemoResource($"calendar:{CalendarId}", "Shopping App team", "calendar", CalendarId, $"https://calendar.demo.invalid/calendar/{CalendarId}")], records);
    }
}

file static class JsonExt
{
    public static string? Str(this JsonObject o, string key) => Prudence.Connectors.Sdk.Json.Str(o, key);
}
