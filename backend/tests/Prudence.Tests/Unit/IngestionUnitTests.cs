using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Prudence.Api.Ingestion;
using Prudence.Connectors.Airbyte;
using Prudence.Connectors.Sdk;
using Prudence.Domain.Ingestion;

namespace Prudence.Tests.Unit;

public sealed class IngestionUnitTests
{
    /// <summary>Plays the part of the docker CLI: records calls and replays scripted protocol output per command.</summary>
    private sealed class FakeDocker : IProcessRunner
    {
        public List<string[]> Calls { get; } = [];
        public Dictionary<string, List<string>> Output { get; } = new();
        public Dictionary<string, string> CopiedFiles { get; } = new();
        public int ExitCode { get; set; }
        public string? LastCopiedDirectory { get; private set; }
        private string _command = "";

        public async IAsyncEnumerable<string> RunAsync(string fileName, IReadOnlyList<string> arguments, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            Calls.Add([.. arguments]);
            switch (arguments[0])
            {
                case "create":
                    _command = arguments.SkipWhile(a => !a.StartsWith("airbyte/")).Skip(1).First();
                    break;
                case "cp":
                    LastCopiedDirectory = arguments[1].TrimEnd('.', '/', '\\');
                    foreach (var f in Directory.GetFiles(LastCopiedDirectory)) CopiedFiles[Path.GetFileName(f)] = await File.ReadAllTextAsync(f, ct);
                    break;
                case "start":
                    foreach (var line in Output.GetValueOrDefault(_command, [])) yield return line;
                    if (ExitCode != 0) throw new ProcessFailedException(ExitCode, "Traceback: boom");
                    break;
            }
        }
    }

    private static ConnectorContext Context(string image = "airbyte/source-faker", string tag = "6.2.38", string config = "{\"count\": 3}") => new()
    {
        Credentials = new Dictionary<string, string> { ["config"] = config },
        Config = new JsonObject { ["image"] = image, ["tag"] = tag },
        Http = new HttpClient(),
        Logger = NullLogger.Instance,
    };

    private static readonly string Catalog = new JsonObject
    {
        ["type"] = "CATALOG",
        ["catalog"] = new JsonObject
        {
            ["streams"] = new JsonArray(
                new JsonObject
                {
                    ["name"] = "users",
                    ["json_schema"] = new JsonObject { ["properties"] = new JsonObject { ["id"] = new JsonObject { ["type"] = "integer" }, ["name"] = new JsonObject { ["type"] = new JsonArray("null", "string") }, ["updated_at"] = new JsonObject { ["type"] = "string", ["format"] = "date-time" } } },
                    ["supported_sync_modes"] = new JsonArray("full_refresh", "incremental"),
                    ["source_defined_primary_key"] = new JsonArray(new JsonArray("id")),
                    ["default_cursor_field"] = new JsonArray("updated_at"),
                },
                new JsonObject { ["name"] = "events", ["json_schema"] = new JsonObject(), ["supported_sync_modes"] = new JsonArray("full_refresh") }),
        },
    }.ToJsonString();

    private static FakeDocker Docker()
    {
        var d = new FakeDocker();
        d.Output["check"] = ["plain text banner", "{\"type\":\"LOG\",\"log\":{\"level\":\"INFO\",\"message\":\"checking\"}}", "{\"type\":\"CONNECTION_STATUS\",\"connectionStatus\":{\"status\":\"SUCCEEDED\"}}"];
        d.Output["discover"] = [Catalog];
        d.Output["read"] =
        [
            "{\"type\":\"RECORD\",\"record\":{\"stream\":\"users\",\"data\":{\"id\":1,\"name\":\"Ada\",\"updated_at\":\"2026-11-01T00:00:00Z\"},\"emitted_at\":1}}",
            "{\"type\":\"RECORD\",\"record\":{\"stream\":\"events\",\"data\":{\"x\":1},\"emitted_at\":1}}",
            "{\"type\":\"RECORD\",\"record\":{\"stream\":\"users\",\"data\":{\"id\":2,\"name\":\"Grace\",\"updated_at\":\"2026-11-02T00:00:00Z\"},\"emitted_at\":1}}",
            "{\"type\":\"STATE\",\"state\":{\"type\":\"STREAM\",\"stream\":{\"stream_descriptor\":{\"name\":\"users\"},\"stream_state\":{\"updated_at\":\"2026-11-02T00:00:00Z\"}}}}",
            "{\"type\":\"LOG\",\"log\":{\"level\":\"WARN\",\"message\":\"slow API\"}}",
        ];
        return d;
    }

    [Fact]
    public void Airbyte_protocol_parser_ignores_non_protocol_lines_and_reads_errors()
    {
        Assert.Null(AirbyteProtocol.Parse("Starting source..."));
        Assert.Null(AirbyteProtocol.Parse("{not json"));
        Assert.Null(AirbyteProtocol.Parse("{\"no\":\"type\"}"));
        var trace = AirbyteProtocol.Parse("{\"type\":\"TRACE\",\"trace\":{\"type\":\"ERROR\",\"error\":{\"message\":\"Invalid API key\"}}}");
        Assert.Equal("Invalid API key", AirbyteProtocol.ErrorMessage(trace!));
        Assert.Equal("public.users", AirbyteProtocol.StreamKey("users", "public"));
    }

    [Fact]
    public async Task Airbyte_runner_is_off_unless_enabled_and_validates_images()
    {
        var off = new AirbyteDockerConnector(new AirbyteOptions(), Docker());
        Assert.Equal(ConnectorAvailability.RequiresConfiguration, off.CurrentAvailability.Availability);
        Assert.Equal(CheckStatus.Misconfigured, (await off.CheckAsync(Context(), default)).Status);

        var docker = Docker();
        var on = new AirbyteDockerConnector(new AirbyteOptions { DockerEnabled = true, AllowedImages = ["airbyte/source-faker"] }, docker);
        Assert.Equal(CheckStatus.Misconfigured, (await on.CheckAsync(Context(image: "evil/source-x"), default)).Status);
        Assert.Equal(CheckStatus.Misconfigured, (await on.CheckAsync(Context(tag: "latest"), default)).Status);
        Assert.Equal(CheckStatus.Misconfigured, (await on.CheckAsync(Context(image: "airbyte/source-github"), default)).Status);
        Assert.Equal(CheckStatus.Misconfigured, (await on.CheckAsync(Context(config: "[1]"), default)).Status);
        Assert.Empty(docker.Calls); // nothing was started for any refused configuration
    }

    [Fact]
    public async Task Airbyte_check_runs_a_limited_container_and_never_puts_secrets_on_the_command_line()
    {
        var docker = Docker();
        var connector = new AirbyteDockerConnector(new AirbyteOptions { DockerEnabled = true }, docker);
        var check = await connector.CheckAsync(Context(config: "{\"api_key\":\"s3cret\"}"), default);
        Assert.True(check.Ok, check.Message);
        Assert.Equal("airbyte/source-faker:6.2.38", check.Identity);

        var create = docker.Calls.Single(c => c[0] == "create");
        Assert.Contains("--memory", create);
        Assert.Contains("--cap-drop", create);
        Assert.DoesNotContain(docker.Calls.SelectMany(c => c), a => a.Contains("s3cret"));
        Assert.Contains("s3cret", docker.CopiedFiles["config.json"]);
        Assert.False(Directory.Exists(docker.LastCopiedDirectory)); // temp files are gone
        Assert.Equal("rm", docker.Calls[^1][0]); // container always removed
    }

    [Fact]
    public async Task Airbyte_discovery_and_incremental_read_map_streams_records_and_state()
    {
        var docker = Docker();
        var connector = new AirbyteDockerConnector(new AirbyteOptions { DockerEnabled = true }, docker);
        var discovery = await connector.DiscoverAsync(Context(), default);
        var users = discovery.Resources.Single(r => r.Key == "stream:users");
        Assert.Equal(ResourceAccess.Available, users.Access);
        Assert.Contains(users.Fields!, f => f.Name == "updated_at" && f.Type == "datetime");
        Assert.Equal(ResourceAccess.Limited, discovery.Resources.Single(r => r.Key == "stream:events").Access); // no primary key

        var saved = "{\"type\":\"STREAM\",\"stream\":{\"stream_descriptor\":{\"name\":\"users\"},\"stream_state\":{\"updated_at\":\"2026-10-01T00:00:00Z\"}}}";
        var request = new SyncRequest("stream:users", "airbyte_stream", "users", SyncModesKnown.Incremental, new Dictionary<string, string> { ["airbyte_state"] = saved });
        var messages = new List<SyncMessage>();
        await foreach (var m in connector.ReadAsync(Context(), request, default)) messages.Add(m);

        var records = messages.OfType<RecordMessage>().Select(m => m.Record).ToList();
        Assert.Equal(["1", "2"], records.Select(r => r.ExternalId));          // only the selected stream, keyed by primary key
        Assert.Equal("Ada", records[0].Title);
        Assert.Equal("2026-11-01T00:00:00Z", records[0].ProviderUpdatedAt);
        Assert.Contains("stream_state", Assert.Single(messages.OfType<StateMessage>()).Cursor);
        Assert.Contains(messages.OfType<LogMessage>(), l => l.Level == "warn" && l.Message == "slow API");
        Assert.DoesNotContain(messages, m => m is CompleteMessage);              // incremental reads never imply deletions

        var catalog = JsonNode.Parse(docker.CopiedFiles["catalog.json"])!;
        Assert.Equal("incremental", catalog["streams"]![0]!["sync_mode"]!.GetValue<string>());
        Assert.Equal("users", JsonNode.Parse(docker.CopiedFiles["state.json"])![0]!["stream"]!["stream_descriptor"]!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task Airbyte_failures_become_provider_errors_with_the_sources_message()
    {
        var docker = Docker();
        docker.Output["read"] = ["{\"type\":\"TRACE\",\"trace\":{\"type\":\"ERROR\",\"error\":{\"message\":\"Rate limit exceeded\"}}}"];
        docker.ExitCode = 1;
        var connector = new AirbyteDockerConnector(new AirbyteOptions { DockerEnabled = true }, docker);
        var request = new SyncRequest("stream:events", "airbyte_stream", "events", SyncModesKnown.FullRefresh, new Dictionary<string, string>());
        var ex = await Assert.ThrowsAsync<ProviderException>(async () => { await foreach (var _ in connector.ReadAsync(Context(), request, default)) { } });
        Assert.Contains("Rate limit exceeded", ex.Message);
        Assert.Equal("rm", docker.Calls[^1][0]);
    }

    [Fact]
    public void Raw_records_keep_previous_versions_and_flag_deletions()
    {
        var org = Guid.NewGuid();
        var job = Guid.NewGuid();
        var r = new RawRecord(org, Guid.NewGuid(), "repo:a/b", "issues", "1");
        var now = DateTimeOffset.UtcNow;
        Assert.Null(r.Apply("{\"t\":1}", "h1", "One", null, null, false, "github", "1.0.0", job, "one", now));
        Assert.Equal(1, r.Version);
        Assert.Null(r.Apply("{\"t\":1}", "h1", "One", null, null, false, "github", "1.0.0", job, "one", now)); // unchanged: no version
        Assert.Equal(1, r.Version);
        var previous = r.Apply("{\"t\":2}", "h2", "Two", null, null, false, "github", "1.0.0", job, "two", now);
        Assert.Equal(1, previous!.Version);
        Assert.Equal("{\"t\":1}", previous.Data);
        var beforeDelete = r.Apply(r.Data, r.ContentHash, r.Title, null, null, true, "github", "1.0.0", job, r.SearchText, now);
        Assert.NotNull(beforeDelete);
        Assert.True(r.Deleted);
        Assert.Equal("{\"t\":2}", r.Data); // content is kept, never erased
    }

    [Fact]
    public void Engine_helpers_sanitize_nul_hash_stably_and_build_search_text()
    {
        Assert.Equal("{\"a\":\"x\\uFFFDy\"}", SyncEngine.Sanitize("{\"a\":\"x\\u0000y\"}"));
        Assert.Equal("{\"a\":\"\\\\u0000\"}", SyncEngine.Sanitize("{\"a\":\"\\\\u0000\"}")); // an escaped backslash is left alone
        Assert.Equal(SyncEngine.Hash("{}"), SyncEngine.Hash("{}"));
        Assert.Equal(64, SyncEngine.Hash("{}").Length);
        var text = SyncEngine.SearchText("Checkout Bug", new JsonObject { ["body"] = "Fails on SAFARI", ["url"] = "https://x", ["n"] = 1 });
        Assert.Contains("checkout bug", text);
        Assert.Contains("fails on safari", text);
        Assert.DoesNotContain("https", text);
    }

    [Fact]
    public void Sync_job_cancel_before_start_finishes_immediately()
    {
        var job = new SyncJob(Guid.NewGuid(), Guid.NewGuid(), "incremental", "manual", null, null);
        job.RequestCancel();
        Assert.Equal(SyncJobStatus.Cancelled, job.Status);
        Assert.NotNull(job.FinishedAt);
    }
}
