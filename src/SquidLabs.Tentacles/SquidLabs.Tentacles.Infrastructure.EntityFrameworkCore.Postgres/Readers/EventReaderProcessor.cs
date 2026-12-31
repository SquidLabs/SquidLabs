using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Dispatch;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.Readers;

/// <summary>
///     Handles events for the readers of <typeparamref name="TContext" />'s event log, one event per transaction.
///     <see cref="EventReaderService{TContext}" /> runs it in the background; tests and tools can call it directly.
/// </summary>
/// <remarks>
///     Several copies of an application can run the same reader. Asking for the next event locks the reader's bookmark
///     row, so one copy handles it while the others get nothing. If that copy dies, Postgres undoes its transaction and
///     releases the row.
/// </remarks>
public sealed class EventReaderProcessor<TContext> where TContext : DbContext
{
    private readonly Dictionary<string, Reader> _readers;
    private readonly IServiceScopeFactory _scopes;
    private readonly IEventSerializer _serializer;

    internal EventReaderProcessor(IServiceScopeFactory scopes, IEnumerable<EventReader<TContext>> readers,
        IEventSerializer serializer)
    {
        _scopes = scopes;
        _serializer = serializer;
        _readers = readers.ToDictionary(r => r.Name, r => new Reader(
                r.Handlers.ToLookup(h => serializer.GetName(h.EventType), StringComparer.Ordinal),
                r.TypeNames(serializer)),
            StringComparer.Ordinal);
    }

    /// <summary>
    ///     Handles the reader's next event: the handlers' work and the bookmark are committed together. Returns false
    ///     if there was nothing to do. If anything fails, all of it is undone and the event comes back next time.
    /// </summary>
    public async Task<bool> HandleNextAsync(string reader, CancellationToken cancellationToken = default)
    {
        if (!_readers.TryGetValue(reader, out var known))
            throw new ArgumentException($"There is no event reader '{reader}'.", nameof(reader));
        if (await TryHandleAsync(reader, known, cancellationToken).ConfigureAwait(false)) return true;

        // Nothing below the high water mark. See if it can move, and look again.
        await AdvanceAsync(cancellationToken).ConfigureAwait(false);
        return await TryHandleAsync(reader, known, cancellationToken).ConfigureAwait(false);
    }

    private async Task AdvanceAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TContext>().AdvanceEventLogAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<bool> TryHandleAsync(string name, Reader reader, CancellationToken cancellationToken)
    {
        // This context only reads the event and moves the bookmark. The handlers get one of their own, on the same
        // connection and transaction, because the steps have to run before theirs is created.
        await using var scope = _scopes.CreateAsyncScope();
        var log = scope.ServiceProvider.GetRequiredService<TContext>();

        // Needed if the application turned on EnableRetryOnFailure, which otherwise rejects transactions like this.
        return await log.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            await using var transaction = await log.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct)
                .ConfigureAwait(false);
            var stored = await log.NextEventAsync(name, reader.Types, ct).ConfigureAwait(false);
            if (stored is not null)
            {
                await RunHandlersAsync(name, reader.Handlers[stored.Type], stored, log, transaction, ct)
                    .ConfigureAwait(false);
                await log.EventDoneAsync(name, stored, ct).ConfigureAwait(false);
            }

            // Also without an event: the bookmark may have moved past events of other types.
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return stored is not null;
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task RunHandlersAsync(string name, IEnumerable<EventHandlerRegistration> handlers, StoredEvent stored,
        TContext log, IDbContextTransaction transaction, CancellationToken cancellationToken)
    {
        var domainEvent = _serializer.Deserialize(stored.Type, stored.Payload) ??
                          throw new InvalidOperationException($"The serializer does not know the event '{stored.Type}'.");

        await using var scope = _scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var connection = log.Database.GetDbConnection();
        var dbTransaction = transaction.GetDbTransaction();

        var context = new EventReaderStepContext(name, stored, connection, dbTransaction);
        foreach (var step in services.GetKeyedServices<IEventReaderStep>(typeof(TContext)))
            await step.RunAsync(context, cancellationToken).ConfigureAwait(false);

        var db = services.GetRequiredService<TContext>();
        // EF Core disposes the context's own connection when it gets another. The copy keeps its data source.
        var own = (DbConnection)((ICloneable)db.Database.GetDbConnection()).Clone();
        try
        {
            db.Database.SetDbConnection(connection);
            await db.Database.UseTransactionAsync(dbTransaction, cancellationToken).ConfigureAwait(false);
            foreach (var registration in handlers)
            {
                var handler = services.GetRequiredService(registration.HandlerType);
                await registration.InvokeAsync(handler, domainEvent, cancellationToken).ConfigureAwait(false);
                // Commits nothing yet. A handler can leave saving to us, or save by itself.
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            // A pooled context is used again, and needs its own connection back.
            await db.Database.UseTransactionAsync(null, CancellationToken.None).ConfigureAwait(false);
            db.Database.SetDbConnection(own, contextOwnsConnection: true);
        }
    }

    private sealed record Reader(ILookup<string, EventHandlerRegistration> Handlers, string[] Types);
}
