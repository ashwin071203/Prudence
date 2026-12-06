using Prudence.Domain.Common;

namespace Prudence.Domain.Notifications;

public enum Severity { Info, Notice, Warning, Critical }

public sealed class Notification : Entity, ITenantScoped
{
    private Notification() { }

    public Notification(Guid organizationId, Guid userId, Severity severity, string category, string title, string? body, string? link)
    {
        OrganizationId = organizationId;
        UserId = userId;
        Severity = severity;
        Category = category;
        Title = title;
        Body = body;
        Link = link;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public Guid OrganizationId { get; private set; }
    public Guid UserId { get; private set; }
    public Severity Severity { get; private set; }
    public string Category { get; private set; } = "";
    public string Title { get; private set; } = "";
    public string? Body { get; private set; }
    public string? Link { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? ReadAt { get; private set; }

    public void MarkRead(DateTimeOffset now) => ReadAt ??= now;
}
