namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.EventStore;

/// <summary>One stored event.</summary>
public sealed class EventStoreEntry
{
    /// <summary>The event's own id (<c>EventId</c>).</summary>
    public Guid EventId { get; init; }

    /// <summary>
    ///     The event's number across the whole store. The database sets it during the insert and it isn't read back,
    ///     so that an application only needs permission to insert: after a save it is still 0 here.
    /// </summary>
    public long Position { get; private set; }

    /// <summary>
    ///     1, 2, 3 for the events of one record. Set by the database, like <see cref="Position" />.
    /// </summary>
    public int OrderNumber { get; private set; }

    /// <summary>The kind of record the event belongs to, from <c>[RecordName]</c> or the aggregate's class name.</summary>
    public required string RecordType { get; init; }

    /// <summary>The record's id as stored in the database, as text.</summary>
    public required string RecordId { get; init; }

    /// <summary>
    ///     The key that event readers keep their place by, from <see cref="EventDeclarations.PartitionBy" />. Empty if
    ///     there is none.
    /// </summary>
    public string PartitionKey { get; init; } = "";

    /// <summary>The event's fixed name, from <c>[EventName]</c>.</summary>
    public required string Type { get; init; }

    /// <summary>The serialized event.</summary>
    public required string Payload { get; init; }

    public DateTimeOffset OccurredAt { get; init; }
}
