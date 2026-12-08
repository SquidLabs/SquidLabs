namespace SquidLabs.Tentacles.Domain.Events;

/// <summary>
///     Something that happened in the domain, raised by an aggregate root.
/// </summary>
public interface IDomainEvent
{
    /// <summary>Unique id of this occurrence. Handlers use it as their idempotency key.</summary>
    Guid EventId { get; }

    /// <summary>When the event happened, in UTC.</summary>
    DateTimeOffset OccurredAt { get; }
}
