using SquidLabs.Tentacles.Domain.Events;

namespace SquidLabs.Tentacles.Application.Events;

/// <summary>
///     An event a module publishes for other modules: its public contract. Keep integration events in a module's
///     public contracts and version them (<c>[EventName("sourcing.quote-chosen.v1")]</c>), so the module's
///     internal domain events can change freely.
/// </summary>
/// <remarks>
///     Domain events (<see cref="Domain.Events.IDomainEvent" />) are raised by aggregates and are internal to
///     their module. A module usually turns the ones other modules care about into integration events in a
///     domain event handler, through <see cref="IEventPublisher" />.
/// </remarks>
public interface IIntegrationEvent
{
    /// <summary>Unique id of this occurrence. Handlers use it to skip duplicates.</summary>
    Guid EventId { get; }

    /// <summary>When the event happened, in UTC.</summary>
    DateTimeOffset OccurredAt { get; }
}

/// <summary>Base record for integration events. The id is a UUIDv7 that always increases within a process, so events sort by creation.</summary>
public abstract record IntegrationEvent : IIntegrationEvent
{
    public Guid EventId { get; init; } = EventIdGenerator.Next();
    public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
}
