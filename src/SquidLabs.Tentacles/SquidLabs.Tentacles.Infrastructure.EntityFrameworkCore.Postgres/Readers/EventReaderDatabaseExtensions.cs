using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.EventStore;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Readers;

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
    public static async Task<long> AdvanceEventStoreAsync(this DbContext context,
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

    /// <summary>
    ///     Marks the event as handled, in the same transaction as <see cref="NextEventAsync" /> and the work.
    /// </summary>
    public static Task EventDoneAsync(this DbContext context, string reader, StoredEvent stored,
        CancellationToken cancellationToken = default) =>
        context.Database.ExecuteSqlRawAsync(
            $"select {Schema(context)}.event_done({{0}}, {{1}}, {{2}}, {{3}}, {{4}}, {{5}}, {{6}})",
            [reader, stored.FromPosition, stored.Position, stored.RecordType, stored.RecordId, stored.OrderNumber,
                stored.WasSetAside], cancellationToken);

    /// <summary>
    ///     Records that the event failed: sets its record aside and moves the bookmark on. Call it after the event's
    ///     own transaction was undone.
    /// </summary>
    public static Task<EventFailureResult> EventFailedAsync(this DbContext context, string reader, StoredEvent stored,
        string error, EventReaderOptions options, CancellationToken cancellationToken = default) =>
        FailureAsync(context, $"select {Schema(context)}.event_failed({FailureParameters}) as \"Value\"",
            [.. FailureValues(reader, stored, error, options)], cancellationToken);

    /// <summary>
    ///     Records that the event was cut off by something else, such as a lost connection, so it is tried again soon.
    ///     After the last of <see cref="EventReaderOptions.InterruptedDelays" /> it counts as failed.
    /// </summary>
    public static Task<EventFailureResult> EventInterruptedAsync(this DbContext context, string reader,
        StoredEvent stored, string error, EventReaderOptions options, CancellationToken cancellationToken = default) =>
        FailureAsync(context,
            $"select {Schema(context)}.event_interrupted({FailureParameters}, {{10}}) as \"Value\"",
            [.. FailureValues(reader, stored, error, options), options.InterruptedDelays.ToArray()],
            cancellationToken);

    /// <summary>
    ///     For an operator: tries a record that was set aside again, from the event that failed. Returns false if it
    ///     isn't set aside.
    /// </summary>
    public static Task<bool> ResendEventsAsync(this DbContext context, string reader, string recordType,
        string recordId, CancellationToken cancellationToken = default) =>
        SingleAsync<bool>(context, $"select {Schema(context)}.event_resend({{0}}, {{1}}, {{2}}) as \"Value\"",
            [reader, recordType, recordId], cancellationToken);

    /// <summary>
    ///     For an operator: starts a paused reader again. Returns false if it isn't paused. Resend the records that are
    ///     set aside first: it handles those before new events, and pauses again if a new event then fails while there
    ///     are still too many.
    /// </summary>
    public static Task<bool> ResumeEventReaderAsync(this DbContext context, string reader,
        CancellationToken cancellationToken = default) =>
        SingleAsync<bool>(context, $"select {Schema(context)}.event_resume({{0}}) as \"Value\"", [reader],
            cancellationToken);

    /// <summary>
    ///     For an operator: sets aside the new event that the reader is at, for one that crashes the process every time.
    ///     Its record is stopped until a resend. Returns the event, or null if there is no new event.
    /// </summary>
    public static Task<SetAsideEvent?> SetAsideCurrentEventAsync(this DbContext context, string reader, string reason,
        CancellationToken cancellationToken = default) =>
        SetAsideAsync(context, reader, reason, null, null, cancellationToken);

    /// <summary>
    ///     For an operator: stops a record until a resend, for one that is set aside already and crashes the process each
    ///     time it is tried again. Returns the event it is at, or null if the record isn't set aside and the reader isn't
    ///     at an event of it.
    /// </summary>
    public static Task<SetAsideEvent?> StopRecordAsync(this DbContext context, string reader, string recordType,
        string recordId, string reason, CancellationToken cancellationToken = default) =>
        SetAsideAsync(context, reader, reason, recordType, recordId, cancellationToken);

    private static async Task<SetAsideEvent?> SetAsideAsync(DbContext context, string reader, string reason,
        string? recordType, string? recordId, CancellationToken cancellationToken)
    {
        // A null value needs a type, or Postgres can't find the function.
        var sql = $"select * from {Schema(context)}.event_set_aside({{0}}, {{1}}, {{2}}, {{3}})";
        return (await context.Database.SqlQueryRaw<SetAsideEvent>(sql, reader, reason, Text(recordType), Text(recordId))
            .ToListAsync(cancellationToken).ConfigureAwait(false)).SingleOrDefault();
    }

    private static NpgsqlParameter Text(string? value) =>
        new() { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)value ?? DBNull.Value };

    /// <summary>How each reader of this store is doing, to alert on.</summary>
    public static Task<List<EventReaderStatus>> GetEventReaderStatusAsync(this DbContext context,
        CancellationToken cancellationToken = default) =>
        context.Database.SqlQueryRaw<EventReaderStatus>($"select * from {Schema(context)}.event_status()")
            .ToListAsync(cancellationToken);

    private const string FailureParameters = "{0}, {1}, {2}, {3}, {4}, {5}, {6}, {7}, {8}, {9}";

    private static object[] FailureValues(string reader, StoredEvent stored, string error, EventReaderOptions options) =>
    [
        reader, stored.FromPosition, stored.Position, stored.RecordType, stored.RecordId, stored.OrderNumber,
        new NpgsqlParameter
            { NpgsqlDbType = NpgsqlDbType.Integer, Value = (object?)stored.Attempts ?? DBNull.Value },
        error, options.RetryDelays.ToArray(), options.MaxSetAside
    ];

    private static async Task<EventFailureResult> FailureAsync(DbContext context, string sql, object[] values,
        CancellationToken cancellationToken) =>
        await SingleAsync<string>(context, sql, values, cancellationToken).ConfigureAwait(false) switch
        {
            "retry" => EventFailureResult.Retry,
            "parked" => EventFailureResult.SetAside,
            "stopped" => EventFailureResult.Stopped,
            "paused" => EventFailureResult.Paused,
            "moved" => EventFailureResult.Moved,
            var other => throw new InvalidOperationException($"Unknown answer '{other}'.")
        };

    private static async Task<T> SingleAsync<T>(DbContext context, string sql, object[] values,
        CancellationToken cancellationToken) =>
        (await context.Database.SqlQueryRaw<T>(sql, values).ToListAsync(cancellationToken).ConfigureAwait(false))
        .Single();

    private static string Schema(DbContext context) => EventStoreScripts.SchemaOf(context);
}
