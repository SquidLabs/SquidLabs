using System.ComponentModel.DataAnnotations.Schema;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.Readers;

/// <summary>An event as a reader gets it from the event log.</summary>
/// <remarks>The column names are fixed, so a naming convention of the application doesn't change them.</remarks>
public sealed class StoredEvent
{
    /// <summary>Where the reader's bookmark was when it got this event.</summary>
    [Column("from_position")] public long FromPosition { get; init; }

    /// <summary>The event's number across the whole log.</summary>
    [Column("position")] public long Position { get; init; }

    [Column("event_id")] public Guid EventId { get; init; }
    [Column("record_type")] public required string RecordType { get; init; }
    [Column("record_id")] public required string RecordId { get; init; }

    /// <summary>1, 2, 3 for the events of one record.</summary>
    [Column("order_number")] public int OrderNumber { get; init; }

    /// <summary>The event's fixed name.</summary>
    [Column("type")] public required string Type { get; init; }

    [Column("payload")] public required string Payload { get; init; }
    [Column("occurred_at")] public DateTimeOffset OccurredAt { get; init; }
}
