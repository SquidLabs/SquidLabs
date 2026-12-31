using System.ComponentModel.DataAnnotations.Schema;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Readers;

/// <summary>An event as a reader gets it from the event store.</summary>
/// <remarks>The column names are fixed, so a naming convention of the application doesn't change them.</remarks>
public sealed class StoredEvent
{
    /// <summary>Where the bookmark of the event's partition key was when it got this event.</summary>
    [Column("from_position")] public long FromPosition { get; init; }

    /// <summary>
    ///     The event's number across the whole store. 0 means that this isn't an event: the reader wrote something down
    ///     that other copies wait for. Commit that, and ask for the next event again.
    /// </summary>
    [Column("position")] public long Position { get; init; }

    [Column("event_id")] public Guid EventId { get; init; }
    [Column("record_type")] public required string RecordType { get; init; }
    [Column("record_id")] public required string RecordId { get; init; }

    /// <summary>The event's partition key, or empty.</summary>
    [Column("partition_key")] public string PartitionKey { get; init; } = "";

    /// <summary>1, 2, 3 for the events of one record.</summary>
    [Column("order_number")] public int OrderNumber { get; init; }

    /// <summary>The event's fixed name.</summary>
    [Column("type")] public required string Type { get; init; }

    [Column("payload")] public required string Payload { get; init; }
    [Column("occurred_at")] public DateTimeOffset OccurredAt { get; init; }

    /// <summary>
    ///     Null for a new event. If the event's record was set aside, how often this event has failed since: 0 if it only
    ///     waited, or after a resend.
    /// </summary>
    [Column("attempts")] public int? Attempts { get; init; }

    /// <summary>Whether the event's record was set aside and is being tried again.</summary>
    [NotMapped] public bool WasSetAside => Attempts is not null;
}
