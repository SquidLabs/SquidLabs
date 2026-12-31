using System.ComponentModel.DataAnnotations.Schema;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.Readers;

/// <summary>How a reader is doing. Alert on it.</summary>
public sealed class EventReaderStatus
{
    [Column("reader")] public required string Reader { get; init; }

    /// <summary>The version that runs. Copies with another version get no events.</summary>
    [Column("version")] public int Version { get; init; }

    /// <summary>
    ///     How many running copies of the application have the running version. If this is 0, nobody handles this
    ///     reader's events. A copy that crashed counts for up to 90 seconds more.
    /// </summary>
    [Column("copies")] public long Copies { get; init; }

    /// <summary>
    ///     How many running copies have a newer version than the one that runs. After a rollback this must be 0: when such
    ///     a copy starts again, it undoes the rollback.
    /// </summary>
    [Column("newer_copies")] public long NewerCopies { get; init; }

    /// <summary>The reader's bookmark.</summary>
    [Column("position")] public long Position { get; init; }

    /// <summary>
    ///     The last event that readers may get. A reader whose bookmark stays below it is stuck, for example at an event
    ///     that crashes the process.
    /// </summary>
    [Column("high_water")] public long HighWater { get; init; }

    /// <summary>Why the reader is paused, or null.</summary>
    [Column("paused")] public string? Paused { get; init; }

    /// <summary>How many records are set aside, including the stopped ones.</summary>
    [Column("parked")] public long SetAside { get; init; }

    /// <summary>How many records have used up their retries and wait for a resend.</summary>
    [Column("stopped")] public long Stopped { get; init; }

    /// <summary>
    ///     After a rollback, how many records wait for a newer version, because only that handles their next event. They
    ///     don't count as set aside.
    /// </summary>
    [Column("waiting")] public long Waiting { get; init; }
}

/// <summary>The event an operator set aside.</summary>
public sealed class SetAsideEvent
{
    [Column("record_type")] public required string RecordType { get; init; }
    [Column("record_id")] public required string RecordId { get; init; }
    [Column("order_number")] public int OrderNumber { get; init; }
    [Column("position")] public long Position { get; init; }
}
