using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Readers;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.EventStore;

/// <summary>
///     What an event store needs from a database. Applications don't call it. Postgres is the only database supported
///     today, so expect this to change when another one is added.
/// </summary>
/// <remarks>
///     The database numbers each event when it is inserted: per record without gaps, and across the whole store.
///     Every method works on the store of the given context, on its connection and current transaction.
/// </remarks>
public interface IEventStoreDatabase
{
    /// <summary>Adds the event types that the application saves. Other types are refused.</summary>
    Task DeclareEventsAsync(DbContext context, string[] types, CancellationToken cancellationToken);

    /// <summary>Fails if the settings can't work with this database. Called at startup if there are readers.</summary>
    Task CheckReaderOptionsAsync(DbContext context, EventReaderOptions options, CancellationToken cancellationToken);

    /// <summary>Adds a reader if it is new, and the event types it handles.</summary>
    Task RegisterReaderAsync(DbContext context, string reader, EventReaderStart start, string[] types,
        CancellationToken cancellationToken);

    /// <summary>
    ///     Finds out up to which event readers may read, so that none can still appear before it. Called without a
    ///     transaction.
    /// </summary>
    Task FindNewEventsAsync(DbContext context, CancellationToken cancellationToken);

    /// <summary>
    ///     The reader's next event, or null if there is none or another copy is busy with this reader. Keeps other copies
    ///     away from this reader until the current transaction ends.
    /// </summary>
    Task<StoredEvent?> NextEventAsync(DbContext context, string reader, string[] types,
        CancellationToken cancellationToken);

    /// <summary>Marks the event as handled, in the transaction of <see cref="NextEventAsync" /> and the work.</summary>
    Task EventDoneAsync(DbContext context, string reader, StoredEvent stored, CancellationToken cancellationToken);

    /// <summary>Sets the event's record aside. Called after the event's own transaction was undone.</summary>
    Task<EventFailureResult> EventFailedAsync(DbContext context, string reader, StoredEvent stored, string error,
        EventReaderOptions options, CancellationToken cancellationToken);

    /// <summary>
    ///     Records that something else cut the event off, so it is tried again soon. After the last of
    ///     <see cref="EventReaderOptions.InterruptedDelays" /> it counts as failed.
    /// </summary>
    Task<EventFailureResult> EventInterruptedAsync(DbContext context, string reader, StoredEvent stored, string error,
        EventReaderOptions options, CancellationToken cancellationToken);

    /// <summary>
    ///     Whether the error has nothing to do with the event: a lost connection, a time limit of the database, a deadlock.
    /// </summary>
    bool IsInterruption(Exception exception, DbConnection connection);
}
