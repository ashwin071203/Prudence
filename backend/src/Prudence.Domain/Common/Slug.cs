using System.Text;

namespace Prudence.Domain.Common;

public static class Slug
{
    public static string From(string value)
    {
        var sb = new StringBuilder(value.Length);
        var lastDash = true;
        foreach (var ch in value.Trim().ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                sb.Append(ch);
                lastDash = false;
            }
            else if (!lastDash)
            {
                sb.Append('-');
                lastDash = true;
            }
        }
        var slug = sb.ToString().Trim('-');
        if (slug.Length > 48) slug = slug[..48].TrimEnd('-');
        return slug.Length == 0 ? "organization" : slug;
    }
}
