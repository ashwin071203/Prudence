using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Prudence.Api.Agents;

namespace Prudence.Tests.Integration;

/// <summary>
/// A stand-in for the local language model. By default it answers with a fixed interpretation that cites the first
/// evidence item, one citation that does not exist (E999) and an over-confident score, so tests can check that
/// PRUDENCE validates citations and caps AI confidence.
/// </summary>
public sealed class FakeChatModel : IChatModel
{
    public volatile bool Unavailable;
    public Func<string, JsonObject>? Respond;
    public ConcurrentQueue<(string System, string User)> Calls { get; } = new();

    public Task<ChatResult> CompleteJsonAsync(string model, string system, string user, JsonObject schema, CancellationToken ct)
    {
        if (Unavailable) throw new ModelUnavailableException($"The model \"{model}\" is not installed in Ollama. Run: ollama pull {model}");
        Calls.Enqueue((system, user));
        var json = Respond?.Invoke(user) ?? Default();
        return Task.FromResult(new ChatResult(json, model, user.Length / 4, 120, 42));
    }

    public static JsonObject Default() => new()
    {
        ["conclusion"] = "The work appears stalled mainly because nothing it depends on has moved.",
        ["confidence"] = 0.99,
        ["root_causes"] = new JsonArray(
            new JsonObject { ["statement"] = "The item has no recent activity in the connected systems.", ["confidence"] = 0.97, ["evidence"] = new JsonArray("E1", "E999"),
                ["assumptions"] = new JsonArray("Activity outside the connected systems is not visible."), ["missing_evidence"] = new JsonArray("Meeting notes") },
            new JsonObject { ["statement"] = "Something unrelated with no support.", ["confidence"] = 0.8, ["evidence"] = new JsonArray("E999") }),
        ["alternatives"] = new JsonArray(new JsonObject { ["statement"] = "Work continues somewhere PRUDENCE cannot see.", ["confidence"] = 0.2, ["evidence"] = new JsonArray("E1") }),
        ["open_questions"] = new JsonArray("Who is expected to review it?"),
        ["follow_ups"] = new JsonArray("Ask the team lead for a status update."),
    };

    public Task<ModelStatus> StatusAsync(string model, CancellationToken ct) =>
        Task.FromResult(Unavailable
            ? new ModelStatus(true, false, model, $"{model} is not installed. Run: ollama pull {model}", [])
            : new ModelStatus(true, true, model, $"{model} is installed.", [model]));
}
