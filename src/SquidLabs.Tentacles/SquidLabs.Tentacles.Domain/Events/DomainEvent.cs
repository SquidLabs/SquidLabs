namespace SquidLabs.Tentacles.Domain.Events;

/// <summary>
///     Base record for domain events. The id is a UUIDv7 that always increases within a process, so events sort by creation.
/// </summary>
public abstract record DomainEvent : IDomainEvent
{
    /// <inheritdoc />
    public Guid EventId { get; init; } = EventIdGenerator.Next();

    /// <inheritdoc />
    public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
}
