using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Prudence.Connectors.Sdk;

/// <summary>How a connector retries transient provider failures.</summary>
public sealed record RetryPolicy
{
    public int MaxAttempts { get; init; } = 3;
    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromMilliseconds(400);
    /// <summary>A Retry-After longer than this is not waited out; the call fails as rate-limited instead.</summary>
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>Replaceable for tests.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    public static readonly RetryPolicy Default = new();
}

/// <summary>A provider call failed in a way the connector can describe precisely.</summary>
public sealed class ProviderException(CheckStatus status, string message, int? httpStatus = null, TimeSpan? retryAfter = null)
    : Exception(message)
{
    public CheckStatus Status { get; } = status;
    public int? HttpStatus { get; } = httpStatus;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

public sealed record ProviderResponse(HttpStatusCode Status, HttpResponseHeaders Headers, JsonNode? Json, string Text)
{
    public string? Header(string name) => Headers.TryGetValues(name, out var v) ? v.FirstOrDefault() : null;
    public JsonObject Object => Json as JsonObject ?? throw new ProviderException(CheckStatus.ProviderError, "The provider returned an unexpected response shape.");
    public JsonArray Array => Json as JsonArray ?? throw new ProviderException(CheckStatus.ProviderError, "The provider returned an unexpected response shape.");
}

public static class ProviderHttp
{
    private const int MaxErrorDetail = 240;

    /// <summary>
    /// Sends a request built by <paramref name="build"/> (called once per attempt), retrying 429, 502, 503, 504 and
    /// network failures with exponential backoff and Retry-After. Non-success responses become <see cref="ProviderException"/>.
    /// </summary>
    public static async Task<ProviderResponse> SendAsync(ConnectorContext context, Func<HttpRequestMessage> build, CancellationToken ct)
    {
        var policy = context.Retry;
        for (var attempt = 1; ; attempt++)
        {
            HttpResponseMessage response;
            using var request = build();
            try
            {
                response = await context.Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (attempt < policy.MaxAttempts) { await policy.Delay(Backoff(policy, attempt), ct); continue; }
                throw new ProviderException(CheckStatus.Unreachable, $"{Host(request)} did not respond in time.");
            }
            catch (OutboundBlockedException ex)
            {
                throw new ProviderException(CheckStatus.Misconfigured, ex.Message);
            }
            catch (HttpRequestException ex) when (ex.InnerException is OutboundBlockedException blocked)
            {
                throw new ProviderException(CheckStatus.Misconfigured, blocked.Message);
            }
            catch (HttpRequestException ex)
            {
                if (attempt < policy.MaxAttempts) { await policy.Delay(Backoff(policy, attempt), ct); continue; }
                context.Logger.LogInformation("Provider {Host} unreachable: {Error}", Host(request), ex.Message);
                throw new ProviderException(CheckStatus.Unreachable, $"Could not reach {Host(request)}.");
            }

            using (response)
            {
                var text = await response.Content.ReadAsStringAsync(ct);
                var status = (int)response.StatusCode;

                if (response.IsSuccessStatusCode)
                    return new ProviderResponse(response.StatusCode, response.Headers, ParseJson(text, response.Content.Headers.ContentType), text);

                var retryAfter = RetryAfter(response);
                var rateLimited = status == 429 || (status == 403 && IsExhaustedQuota(response));
                var transient = rateLimited || status is 502 or 503 or 504;

                if (transient && attempt < policy.MaxAttempts)
                {
                    var wait = retryAfter ?? Backoff(policy, attempt);
                    if (wait <= policy.MaxDelay)
                    {
                        context.Logger.LogInformation("Provider {Host} returned {Status}; retrying in {Delay} ms", Host(request), status, (int)wait.TotalMilliseconds);
                        await policy.Delay(wait, ct);
                        continue;
                    }
                }

                var detail = ProviderMessage(text);
                throw status switch
                {
                    _ when rateLimited => new ProviderException(CheckStatus.RateLimited,
                        retryAfter is { } ra
                            ? $"{Host(request)} is rate limiting requests; try again in {Math.Ceiling(ra.TotalSeconds):0} s."
                            : $"{Host(request)} is rate limiting requests; try again later.", status, retryAfter),
                    401 => new ProviderException(CheckStatus.AuthFailed, $"{Host(request)} rejected the credentials{Suffix(detail)}", status),
                    403 => new ProviderException(CheckStatus.Forbidden, $"The credentials are valid but lack permission{Suffix(detail)}", status),
                    404 => new ProviderException(CheckStatus.ProviderError, $"{Host(request)} returned not found{Suffix(detail)}", status),
                    >= 500 => new ProviderException(CheckStatus.ProviderError, $"{Host(request)} had a server error ({status}).", status),
                    _ => new ProviderException(CheckStatus.ProviderError, $"{Host(request)} returned {status}{Suffix(detail)}", status),
                };
            }
        }
    }

    public static Task<ProviderResponse> GetAsync(ConnectorContext context, string url, Action<HttpRequestMessage> authorize, CancellationToken ct)
        => SendAsync(context, () =>
        {
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            authorize(req);
            return req;
        }, ct);

    public static Action<HttpRequestMessage> Bearer(string token) => r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

    public static Action<HttpRequestMessage> Basic(string user, string secret) => r => r.Headers.Authorization =
        new AuthenticationHeaderValue("Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{user}:{secret}")));

    /// <summary>Runs a provider operation and converts failures into a <see cref="ConnectionCheck"/>.</summary>
    public static async Task<ConnectionCheck> CheckAsync(Func<Task<ConnectionCheck>> run)
    {
        try { return await run(); }
        catch (ProviderException ex) { return ConnectionCheck.Fail(ex.Status, ex.Message); }
        catch (ConnectorConfigurationException ex) { return ConnectionCheck.Fail(CheckStatus.Misconfigured, ex.Message); }
    }

    private static JsonNode? ParseJson(string text, MediaTypeHeaderValue? contentType)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var media = contentType?.MediaType ?? "";
        if (!media.Contains("json", StringComparison.OrdinalIgnoreCase) && !(text.TrimStart() is ['{', ..] or ['[', ..])) return null;
        try { return JsonNode.Parse(text); }
        catch (JsonException) { return null; }
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter is { } ra)
        {
            if (ra.Delta is { } d) return d;
            if (ra.Date is { } date) return date - DateTimeOffset.UtcNow is { } diff && diff > TimeSpan.Zero ? diff : TimeSpan.Zero;
        }
        // GitHub and others: X-RateLimit-Reset (epoch seconds) when the remaining quota is zero.
        if (IsExhaustedQuota(response) && response.Headers.TryGetValues("X-RateLimit-Reset", out var reset)
            && long.TryParse(reset.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var epoch))
        {
            var wait = DateTimeOffset.FromUnixTimeSeconds(epoch) - DateTimeOffset.UtcNow;
            return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }
        return null;
    }

    private static bool IsExhaustedQuota(HttpResponseMessage response) =>
        response.Headers.TryGetValues("X-RateLimit-Remaining", out var v) && v.FirstOrDefault() == "0";

    private static TimeSpan Backoff(RetryPolicy policy, int attempt) =>
        TimeSpan.FromMilliseconds(policy.BaseDelay.TotalMilliseconds * Math.Pow(2, attempt - 1) * (0.8 + Random.Shared.NextDouble() * 0.4));

    private static string Host(HttpRequestMessage request) => request.RequestUri?.Host ?? "The provider";

    private static string Suffix(string? detail) => detail is null ? "." : $": {detail}";

    /// <summary>Extracts a short, single-line provider error message. Provider text is untrusted and is only ever displayed.</summary>
    private static string? ProviderMessage(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string? message = null;
        try
        {
            if (JsonNode.Parse(text) is JsonObject o)
                message = Str(o["message"]) ?? Str(o["error_description"]) ?? Str(o["error"])
                    ?? (o["errorMessages"] is JsonArray em && em.Count > 0 ? Str(em[0]) : null)
                    ?? (o["error"] is JsonObject eo ? Str(eo["message"]) : null);
        }
        catch (JsonException) { }
        if (message is null) return null;
        message = string.Join(' ', message.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return message.Length > MaxErrorDetail ? message[..MaxErrorDetail] + "…" : message.TrimEnd('.') + ".";

        static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
    }
}

public static class Pagination
{
    /// <summary>Parses the RFC 8288 Link header and returns the <c>rel="next"</c> URL, if any.</summary>
    public static string? NextLink(ProviderResponse response) => NextLink(response.Header("Link"));

    public static string? NextLink(string? header)
    {
        if (string.IsNullOrEmpty(header)) return null;
        foreach (var part in header.Split(','))
        {
            var segments = part.Split(';');
            if (segments.Length < 2) continue;
            var url = segments[0].Trim();
            if (!url.StartsWith('<') || !url.EndsWith('>')) continue;
            if (segments.Skip(1).Any(s => s.Trim().Replace(" ", "") is "rel=\"next\"" or "rel=next"))
                return url[1..^1];
        }
        return null;
    }
}

public static class Json
{
    public static string? Str(this JsonNode? node, string property) =>
        node is JsonObject o && o[property] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static long? Long(this JsonNode? node, string property) =>
        node is JsonObject o && o[property] is JsonValue v
            ? v.TryGetValue<long>(out var l) ? l : v.TryGetValue<double>(out var d) ? (long)d : null
            : null;

    public static bool? Bool(this JsonNode? node, string property) =>
        node is JsonObject o && o[property] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    public static IEnumerable<JsonObject> Objects(this JsonNode? node, string? property = null)
    {
        var target = property is null ? node : (node as JsonObject)?[property];
        return target is JsonArray a ? a.OfType<JsonObject>() : [];
    }
}
