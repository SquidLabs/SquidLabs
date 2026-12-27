namespace SquidLabs.Tentacles.Domain.Events;

/// <summary>
///     Base record for domain events. The id is a UUIDv7, so events sort by creation time.
/// </summary>
public abstract record DomainEvent : IDomainEvent
{
    /// <inheritdoc />
    public Guid EventId { get; init; } = Guid.CreateVersion7();

    /// <inheritdoc />
    public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
}
