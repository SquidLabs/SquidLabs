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

    /// <summary>
    ///     Adds a reader if it is new. If the version is newer than the running one, it takes over and copies with an
    ///     older version get no more events, of any partition key. That waits for the events that are being handled. Fails if this version was
    ///     registered with other types.
    /// </summary>
    Task RegisterReaderAsync(DbContext context, string reader, int version, EventReaderStart start, string[] types,
        CancellationToken cancellationToken);

    /// <summary>Says that a copy of the application is running, and which versions of its readers it has.</summary>
    Task CopySeenAsync(DbContext context, Guid copy, string[] readers, int[] versions,
        CancellationToken cancellationToken);

    /// <summary>Says that a copy of the application stops.</summary>
    Task CopyGoneAsync(DbContext context, Guid copy, CancellationToken cancellationToken);

    /// <summary>
    ///     Finds out up to which event readers may read, so that none can still appear before it. Called without a
    ///     transaction.
    /// </summary>
    Task FindNewEventsAsync(DbContext context, CancellationToken cancellationToken);

    /// <summary>
    ///     The reader's next event, or null if there is none, others are busy with every partition key that has one, or
    ///     another version of the reader runs. An event with <see cref="StoredEvent.Position" /> 0 means: commit, and ask
    ///     again. Keeps others away from the event's partition key until the current transaction ends. Keys take turns,
    ///     and events without a key have the empty one.
    /// </summary>
    Task<StoredEvent?> NextEventAsync(DbContext context, string reader, int version,
        CancellationToken cancellationToken);

    /// <summary>Marks the event as handled, in the transaction of <see cref="NextEventAsync" /> and the work.</summary>
    Task EventDoneAsync(DbContext context, string reader, int version, StoredEvent stored,
        CancellationToken cancellationToken);

    /// <summary>Sets the event's record aside. Called after the event's own transaction was undone.</summary>
    Task<EventFailureResult> EventFailedAsync(DbContext context, string reader, int version, StoredEvent stored,
        string error, EventReaderOptions options, CancellationToken cancellationToken);

    /// <summary>
    ///     Records that something else cut the event off, so it is tried again soon. After the last of
    ///     <see cref="EventReaderOptions.InterruptedDelays" /> it counts as failed.
    /// </summary>
    Task<EventFailureResult> EventInterruptedAsync(DbContext context, string reader, int version, StoredEvent stored,
        string error, EventReaderOptions options, CancellationToken cancellationToken);

    /// <summary>
    ///     Whether the error has nothing to do with the event: a lost connection, a time limit of the database, a deadlock.
    /// </summary>
    bool IsInterruption(Exception exception, DbConnection connection);
}
