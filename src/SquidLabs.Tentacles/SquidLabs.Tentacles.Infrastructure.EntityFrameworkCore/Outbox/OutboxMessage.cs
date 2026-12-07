namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;

/// <summary>
///     A domain event stored in the same transaction as the aggregate that raised it, waiting to be dispatched.
/// </summary>
public sealed class OutboxMessage
{
    /// <summary>The domain event's own id (<c>IDomainEvent.EventId</c>), so handlers can de-duplicate on it.</summary>
    public Guid Id { get; init; }

    /// <summary>Stable event name, from <c>[DomainEventName]</c> or the type's full name.</summary>
    public required string Type { get; init; }

    /// <summary>The event serialized as JSON.</summary>
    public required string Payload { get; init; }

    public DateTimeOffset OccurredAt { get; init; }

    /// <summary>The CLR type name of the aggregate that raised the event.</summary>
    public string? AggregateType { get; init; }

    /// <summary>The aggregate's id, as a string.</summary>
    public string? AggregateId { get; init; }

    /// <summary>Set by the dispatcher once every handler has processed the event.</summary>
    public DateTimeOffset? ProcessedAt { get; set; }

    public int Attempts { get; set; }

    public string? LastError { get; set; }
}
