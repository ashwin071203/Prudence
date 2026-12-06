namespace Prudence.Domain.Common;

/// <summary>Base type for persisted aggregates. Ids are client-independent GUIDv7 (time-ordered, index friendly).</summary>
public abstract class Entity
{
    public Guid Id { get; protected init; } = Guid.CreateVersion7();
}

/// <summary>
/// Marker for every record that belongs to exactly one organization (tenant).
/// The persistence layer applies a global query filter on <see cref="OrganizationId"/> for all implementors,
/// so tenant isolation is enforced structurally rather than by each query remembering to filter.
/// </summary>
public interface ITenantScoped
{
    Guid OrganizationId { get; }
}

/// <summary>Where a record came from. Demo data must always stay visibly distinct from live synchronized data.</summary>
public enum DataOrigin
{
    Live = 0,
    Demo = 1,
    Manual = 2,
}
