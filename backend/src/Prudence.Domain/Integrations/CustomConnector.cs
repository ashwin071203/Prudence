using Prudence.Domain.Common;

namespace Prudence.Domain.Integrations;

/// <summary>An organization-private connector defined declaratively in the Developer area.</summary>
public sealed class CustomConnector : Entity, ITenantScoped
{
    private CustomConnector() { }

    public CustomConnector(Guid organizationId, string key, string name, Guid createdByUserId)
    {
        OrganizationId = organizationId;
        Key = key;
        Name = name;
        CreatedByUserId = createdByUserId;
        CreatedAt = UpdatedAt = DateTimeOffset.UtcNow;
    }

    public Guid OrganizationId { get; private set; }
    public string Key { get; private set; } = "";
    public string Name { get; private set; } = "";
    public string? PublishedVersion { get; private set; }
    public Guid CreatedByUserId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public List<CustomConnectorVersion> Versions { get; private set; } = [];

    public CustomConnectorVersion? Draft => Versions.FirstOrDefault(v => v.PublishedAt is null);
    public CustomConnectorVersion? Published => PublishedVersion is null ? null : Versions.FirstOrDefault(v => v.Version == PublishedVersion);

    public void Rename(string name) { Name = name; UpdatedAt = DateTimeOffset.UtcNow; }

    public void MarkPublished(CustomConnectorVersion version)
    {
        version.Publish();
        PublishedVersion = version.Version;
        Name = version.Name;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}

/// <summary>An immutable-once-published version of a custom connector definition.</summary>
public sealed class CustomConnectorVersion : Entity, ITenantScoped
{
    private CustomConnectorVersion() { }

    public CustomConnectorVersion(Guid organizationId, Guid customConnectorId, string version, string name, string specJson, Guid authorUserId)
    {
        OrganizationId = organizationId;
        CustomConnectorId = customConnectorId;
        Version = version;
        Name = name;
        SpecJson = specJson;
        AuthorUserId = authorUserId;
        CreatedAt = UpdatedAt = DateTimeOffset.UtcNow;
    }

    public Guid OrganizationId { get; private set; }
    public Guid CustomConnectorId { get; private set; }
    public string Version { get; private set; } = "";
    public string Name { get; private set; } = "";
    public string SpecJson { get; private set; } = "{}";
    public Guid AuthorUserId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public DateTimeOffset? PublishedAt { get; private set; }

    public void UpdateDraft(string version, string name, string specJson)
    {
        if (PublishedAt is not null) throw new InvalidOperationException("Published versions are immutable.");
        Version = version;
        Name = name;
        SpecJson = specJson;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    internal void Publish() => PublishedAt ??= DateTimeOffset.UtcNow;
}
