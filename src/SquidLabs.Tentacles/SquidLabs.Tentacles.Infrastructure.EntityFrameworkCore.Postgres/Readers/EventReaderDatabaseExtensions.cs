using Microsoft.EntityFrameworkCore;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.EventLog;

// The only text put into the SQL is the schema, a quoted identifier from the model. Values are parameters.
#pragma warning disable EF1002

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.Readers;

/// <summary>
///     The database functions behind event readers. <see cref="EventReaderProcessor{TContext}" /> calls them in the
///     right order; use them directly only for tools and tests.
/// </summary>
public static class EventReaderDatabaseExtensions
{
    /// <summary>
    ///     Moves the high water mark, below which no event can still appear, as far as is safe. Returns where it is.
    ///     Must not run in a transaction that has written anything.
    /// </summary>
    public static async Task<long> AdvanceEventLogAsync(this DbContext context,
        CancellationToken cancellationToken = default) =>
        (await context.Database.SqlQueryRaw<long>($"select {Schema(context)}.event_advance() as \"Value\"")
            .ToListAsync(cancellationToken).ConfigureAwait(false)).Single();

    /// <summary>
    ///     Adds a reader if it is new. A known reader keeps its bookmark, and gets the types it doesn't have yet.
    /// </summary>
    public static Task RegisterEventReaderAsync(this DbContext context, string reader, EventReaderStart start,
        string[] types, CancellationToken cancellationToken = default) =>
        context.Database.ExecuteSqlRawAsync($"select {Schema(context)}.event_register({{0}}, {{1}}, {{2}})",
            [reader, start == EventReaderStart.Beginning, types], cancellationToken);

    /// <summary>
    ///     The reader's next event, or null if there is none or another copy is busy with this reader. Fails if the
    ///     event isn't one of the types that the caller handles. Keeps the reader locked until the current transaction ends.
    /// </summary>
    public static async Task<StoredEvent?> NextEventAsync(this DbContext context, string reader, string[] types,
        CancellationToken cancellationToken = default)
    {
        if (context.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Start a transaction first: it keeps the reader locked.");
        return (await context.Database.SqlQueryRaw<StoredEvent>(
                $"select * from {Schema(context)}.event_next({{0}}, {{1}})", reader, types)
            .ToListAsync(cancellationToken).ConfigureAwait(false)).SingleOrDefault();
    }

    /// <summary>Moves the reader's bookmark past the event, in the same transaction as <see cref="NextEventAsync" />.</summary>
    public static Task EventDoneAsync(this DbContext context, string reader, StoredEvent stored,
        CancellationToken cancellationToken = default) =>
        context.Database.ExecuteSqlRawAsync($"select {Schema(context)}.event_done({{0}}, {{1}}, {{2}})",
            [reader, stored.FromPosition, stored.Position], cancellationToken);

    private static string Schema(DbContext context) => EventLogScripts.SchemaOf(context);
}
