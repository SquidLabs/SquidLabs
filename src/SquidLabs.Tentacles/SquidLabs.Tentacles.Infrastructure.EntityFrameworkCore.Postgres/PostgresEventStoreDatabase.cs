using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.EventStore;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.EventStore;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.Readers;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Readers;

// The only text put into the SQL is the schema, a quoted identifier from the model. Values are parameters.
#pragma warning disable EF1002

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres;

/// <summary>Calls the functions that <see cref="EventStoreScripts" /> creates.</summary>
internal sealed class PostgresEventStoreDatabase(ILogger<PostgresEventStoreDatabase>? logger = null)
    : IEventStoreDatabase
{
    public Task DeclareEventsAsync(DbContext context, string[] types, CancellationToken cancellationToken) =>
        context.Database.ExecuteSqlRawAsync($"select {EventStoreScripts.SchemaOf(context)}.event_declare({{0}})",
            [types], cancellationToken);

    public async Task CheckReaderOptionsAsync(DbContext context, EventReaderOptions options,
        CancellationToken cancellationToken)
    {
        var idle = TimeSpan.FromMilliseconds((await context.Database.SqlQueryRaw<int>(
                "select setting::int as \"Value\" from pg_catalog.pg_settings where name = 'idle_in_transaction_session_timeout'")
            .ToListAsync(cancellationToken).ConfigureAwait(false)).Single());

        if (idle == TimeSpan.Zero)
            logger?.LogWarning(
                "Postgres has no idle_in_transaction_session_timeout for {Context}. If a copy of the application freezes, its event readers stop in every copy",
                context.GetType().Name);
        else if (options.HandlerTimeout >= idle)
            throw new InvalidOperationException(
                $"The event readers' HandlerTimeout ({options.HandlerTimeout}) must be shorter than Postgres's " +
                $"idle_in_transaction_session_timeout ({idle}).");
    }

    public Task RegisterReaderAsync(DbContext context, string reader, int version, EventReaderStart start,
        string[] types, CancellationToken cancellationToken) =>
        context.RegisterEventReaderAsync(reader, version, start, types, cancellationToken);

    public Task CopySeenAsync(DbContext context, Guid copy, string[] readers, int[] versions,
        CancellationToken cancellationToken) =>
        context.EventCopySeenAsync(copy, readers, versions, cancellationToken);

    public Task CopyGoneAsync(DbContext context, Guid copy, CancellationToken cancellationToken) =>
        context.EventCopyGoneAsync(copy, cancellationToken);

    public Task FindNewEventsAsync(DbContext context, CancellationToken cancellationToken) =>
        context.AdvanceEventStoreAsync(cancellationToken);

    public Task<StoredEvent?> NextEventAsync(DbContext context, string reader, int version,
        CancellationToken cancellationToken) =>
        EventReaderDatabaseExtensions.NextEventAsync(context, reader, version, cancellationToken);

    public Task EventDoneAsync(DbContext context, string reader, int version, StoredEvent stored,
        CancellationToken cancellationToken) =>
        EventReaderDatabaseExtensions.EventDoneAsync(context, reader, version, stored, cancellationToken);

    public Task<EventFailureResult> EventFailedAsync(DbContext context, string reader, int version,
        StoredEvent stored, string error, EventReaderOptions options, CancellationToken cancellationToken) =>
        EventReaderDatabaseExtensions.EventFailedAsync(context, reader, version, stored, error, options,
            cancellationToken);

    public Task<EventFailureResult> EventInterruptedAsync(DbContext context, string reader, int version,
        StoredEvent stored, string error, EventReaderOptions options, CancellationToken cancellationToken) =>
        EventReaderDatabaseExtensions.EventInterruptedAsync(context, reader, version, stored, error, options,
            cancellationToken);

    public bool IsInterruption(Exception exception, DbConnection connection)
    {
        if (connection.State != ConnectionState.Open) return true;
        for (var e = exception; e is not null; e = e.InnerException)
            switch (e)
            {
                case PostgresException p:
                    return p.IsTransient || p.SqlState is
                        PostgresErrorCodes.QueryCanceled or
                        "25P03" or // idle_in_transaction_session_timeout
                        "25P04" or // transaction_timeout
                        PostgresErrorCodes.LockNotAvailable or
                        PostgresErrorCodes.DeadlockDetected or
                        PostgresErrorCodes.SerializationFailure or
                        PostgresErrorCodes.AdminShutdown;
                case NpgsqlException:
                    // Not an answer from the server: the connection failed or a command took too long.
                    return true;
            }

        return false;
    }
}
