using System.Globalization;

namespace Prudence.Connectors.Sdk;

/// <summary>Small helpers shared by connector readers.</summary>
public static class SyncHelpers
{
    /// <summary>Returns the later of two ISO-8601 timestamps, keeping the original text. Unparseable values lose.</summary>
    public static string? Later(string? current, string? candidate)
    {
        if (candidate is null || !TryParse(candidate, out var c)) return current;
        if (current is null || !TryParse(current, out var a)) return candidate;
        return c > a ? candidate : current;
    }

    public static bool TryParse(string value, out DateTimeOffset result) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out result);

    public static string Iso(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>Slack-style "seconds.micro" timestamps compare numerically, not as text.</summary>
    public static string? LaterTs(string? current, string? candidate)
    {
        if (candidate is null || !decimal.TryParse(candidate, NumberStyles.Number, CultureInfo.InvariantCulture, out var c)) return current;
        if (current is null || !decimal.TryParse(current, NumberStyles.Number, CultureInfo.InvariantCulture, out var a)) return candidate;
        return c > a ? candidate : current;
    }
}
