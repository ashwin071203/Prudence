using Prudence.Domain.Common;

namespace Prudence.Domain.Organizations;

/// <summary>The tenant. Every business record in PRUDENCE belongs to exactly one organization.</summary>
public sealed class Organization : Entity
{
    private Organization() { }

    public Organization(string name, string slug, string timeZone, DataOrigin origin = DataOrigin.Live)
    {
        Name = name.Trim();
        Slug = slug;
        TimeZone = timeZone;
        Origin = origin;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public string Name { get; private set; } = "";
    public string Slug { get; private set; } = "";
    public string? Industry { get; private set; }
    public string? Size { get; private set; }
    public string TimeZone { get; private set; } = "UTC";
    public TimeOnly WorkdayStart { get; private set; } = new(9, 0);
    public TimeOnly WorkdayEnd { get; private set; } = new(17, 30);
    /// <summary>Demo organizations hold only clearly-labelled synthetic data.</summary>
    public DataOrigin Origin { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? OnboardingCompletedAt { get; private set; }
    /// <summary>Focus areas chosen during onboarding (e.g. "delivery", "customers"). Drives default dashboard emphasis.</summary>
    public List<string> FocusAreas { get; private set; } = [];

    public void UpdateProfile(string name, string? industry, string? size, string timeZone, TimeOnly workdayStart, TimeOnly workdayEnd)
    {
        Name = name.Trim();
        Industry = string.IsNullOrWhiteSpace(industry) ? null : industry.Trim();
        Size = string.IsNullOrWhiteSpace(size) ? null : size.Trim();
        TimeZone = timeZone;
        WorkdayStart = workdayStart;
        WorkdayEnd = workdayEnd;
    }

    public void SetFocusAreas(IEnumerable<string> areas) => FocusAreas = areas.Distinct().ToList();

    public void CompleteOnboarding(DateTimeOffset now) => OnboardingCompletedAt ??= now;
}
