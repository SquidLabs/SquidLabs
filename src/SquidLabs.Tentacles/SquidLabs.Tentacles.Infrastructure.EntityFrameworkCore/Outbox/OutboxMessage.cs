namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;

/// <summary>
///     A domain or integration event stored in the same transaction as the change that produced it, waiting for
///     the <see cref="Dispatch.OutboxDispatcher{TContext}" /> to deliver it.
/// </summary>
public sealed class OutboxMessage
{
    /// <summary>The event's own id (<c>EventId</c>), so handlers can de-duplicate on it.</summary>
    public Guid Id { get; init; }

    /// <summary>Stable event name, from <c>[EventName]</c> or the type's full name.</summary>
    public required string Type { get; init; }

    /// <summary>The event serialized as JSON.</summary>
    public required string Payload { get; init; }

    public DateTimeOffset OccurredAt { get; init; }

    /// <summary>The CLR type name of the aggregate that raised the event. Null for published integration events.</summary>
    public string? AggregateType { get; init; }

    /// <summary>The aggregate's id, as a string.</summary>
    public string? AggregateId { get; init; }

    /// <summary>Set once every handler has processed the event.</summary>
    public DateTimeOffset? ProcessedAt { get; set; }

    /// <summary>Set when the event has failed <c>MaxAttempts</c> times. It is not retried after that.</summary>
    public DateTimeOffset? FailedAt { get; set; }

    public int Attempts { get; set; }

    public string? LastError { get; set; }

    /// <summary>Earliest time of the next delivery attempt, after a failure. Null means now.</summary>
    public DateTimeOffset? NextAttemptAt { get; set; }

    /// <summary>The dispatcher instance that has claimed the message, until <see cref="LockedUntil" />.</summary>
    public Guid? LockedBy { get; set; }

    public DateTimeOffset? LockedUntil { get; set; }

    internal static OutboxMessage Create(IEventSerializer serializer, Guid eventId, DateTimeOffset occurredAt,
        object @event, string? aggregateType = null, string? aggregateId = null) => new()
    {
        Id = eventId,
        Type = serializer.GetName(@event.GetType()),
        Payload = serializer.Serialize(@event),
        OccurredAt = occurredAt,
        AggregateType = aggregateType,
        AggregateId = aggregateId
    };
}
