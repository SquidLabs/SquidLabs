using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Dispatch;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.EventStore;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Readers;

/// <summary>
///     Handles events for the readers of <typeparamref name="TContext" />'s event store, one event per transaction.
///     <see cref="EventReaderService{TContext}" /> runs it in the background; tests and tools can call it directly.
/// </summary>
/// <remarks>
///     Several copies of an application can run the same reader, and one copy can call this several times at once. Asking
///     for the next event locks its partition key, so nobody else gets an event of that key. If the copy dies, the database
///     undoes its transaction and releases the key.
/// </remarks>
public sealed class EventReaderProcessor<TContext> where TContext : DbContext
{
    private readonly Dictionary<string, Reader> _readers;
    private readonly IServiceScopeFactory _scopes;
    private readonly IEventSerializer _serializer;
    private readonly EventReaderOptions _options;
    private readonly ILogger _logger;

    internal EventReaderProcessor(IServiceScopeFactory scopes, IEnumerable<EventReader<TContext>> readers,
        IEventSerializer serializer, IEventStoreDatabase database, EventReaderOptions options,
        ILogger<EventReaderProcessor<TContext>> logger)
    {
        Database = database;
        _options = options;
        _logger = logger;
        _scopes = scopes;
        _serializer = serializer;
        _readers = readers.ToDictionary(r => r.Name, r => new Reader(
                r.Handlers.ToLookup(h => serializer.GetName(h.EventType), StringComparer.Ordinal), r.Version),
            StringComparer.Ordinal);
    }

    internal IEventStoreDatabase Database { get; }

    /// <summary>
    ///     Handles the reader's next event: the handlers' work and the bookmark are committed together. Returns false
    ///     if there was nothing to do.
    /// </summary>
    /// <remarks>
    ///     If a handler fails, its work is undone, the failure is logged and recorded in the database, and this returns
    ///     true. It only throws for problems that aren't about the event, such as a database that can't be reached.
    /// </remarks>
    public async Task<bool> HandleNextAsync(string reader, CancellationToken cancellationToken = default)
    {
        if (!_readers.TryGetValue(reader, out var known))
            throw new ArgumentException($"There is no event reader '{reader}'.", nameof(reader));
        if (await TryHandleAsync(reader, known, cancellationToken).ConfigureAwait(false)) return true;

        // Nothing among the events that readers may get. See if there are newer ones, and look again.
        await FindNewEventsAsync(known, cancellationToken).ConfigureAwait(false);
        return await TryHandleAsync(reader, known, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Looking is cheap next to handling events. Events that were saved at the same moment as others can take two
    ///     looks, so this is more often than an idle reader looks.
    /// </summary>
    private bool LooksAgain(Reader reader)
    {
        var elapsed = Stopwatch.GetElapsedTime(reader.LookedAt);
        return elapsed >= _options.PollInterval || elapsed >= LookWhileBusy;
    }

    private static readonly TimeSpan LookWhileBusy = TimeSpan.FromMilliseconds(250);

    private async Task FindNewEventsAsync(Reader reader, CancellationToken cancellationToken)
    {
        reader.LookedAt = Stopwatch.GetTimestamp();
        await using var scope = _scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TContext>();
        await Database.FindNewEventsAsync(context, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> TryHandleAsync(string name, Reader reader, CancellationToken cancellationToken)
    {
        StoredEvent? stored;
        do stored = await HandleOnceAsync(name, reader, cancellationToken).ConfigureAwait(false);
        while (stored is { Position: 0 });
        if (stored is null) return false;

        // A backlog keeps the reader busy, so it wouldn't otherwise look for newly saved events, and those have to take
        // turns with it.
        if (stored.WasSetAside || LooksAgain(reader))
            await FindNewEventsAsync(reader, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<StoredEvent?> HandleOnceAsync(string name, Reader reader, CancellationToken cancellationToken)
    {
        // This context only reads the event and moves the bookmark. The handlers get one of their own, on the same
        // connection and transaction, because the steps have to run before theirs is created.
        await using var scope = _scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<TContext>();

        // The strategy is needed if the application turned on EnableRetryOnFailure, which otherwise rejects transactions
        // like this. It doesn't see errors of the event itself, because the reader has its own waits for those.
        StoredEvent? stored = null;
        Exception? error = null;
        var interrupted = false;
        await store.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            await using var transaction = await store.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct)
                .ConfigureAwait(false);
            stored = await Database.NextEventAsync(store, name, reader.Version, ct).ConfigureAwait(false);
            if (stored is null or { Position: 0 })
            {
                // With 0, something was written down that others wait for.
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return;
            }

            // For an event that crashes the process: this is the last thing that is logged.
            _logger.LogDebug("Event reader {Reader} starts event {Position} of {RecordType} {RecordId} in key {PartitionKey}",
                name, stored.Position, stored.RecordType, stored.RecordId, stored.PartitionKey);
            try
            {
                await RunWithLimitAsync(name, reader.Handlers[stored.Type], stored, store, transaction, ct)
                    .ConfigureAwait(false);
                await Database.EventDoneAsync(store, name, reader.Version, stored, ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                error = e;
                interrupted = e is not HandlerTimeoutException &&
                              Database.IsInterruption(e, store.Database.GetDbConnection());
            }
        }, cancellationToken).ConfigureAwait(false);

        if (stored is not null && error is not null)
            await RecordAsync(name, reader.Version, stored, error, interrupted, cancellationToken).ConfigureAwait(false);
        return stored;
    }

    private async Task RecordAsync(string name, int version, StoredEvent stored, Exception error, bool interrupted,
        CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TContext>();
        var text = Describe(error);
        var result = interrupted
            ? await Database.EventInterruptedAsync(db, name, version, stored, text, _options, cancellationToken)
                .ConfigureAwait(false)
            : await Database.EventFailedAsync(db, name, version, stored, text, _options, cancellationToken)
                .ConfigureAwait(false);

        var level = result switch
        {
            EventFailureResult.Paused => LogLevel.Critical,
            EventFailureResult.Moved or EventFailureResult.Retry => LogLevel.Warning,
            _ => LogLevel.Error
        };
        _logger.Log(level, error,
            "Event reader {Reader} could not handle event {Position} ({EventType}, number {OrderNumber} of {RecordType} {RecordId} in key {PartitionKey}): {Result}",
            name, stored.Position, stored.Type, stored.OrderNumber, stored.RecordType, stored.RecordId,
            stored.PartitionKey, result);
    }

    private static string Describe(Exception exception)
    {
        var inner = exception.GetBaseException();
        var text = ReferenceEquals(inner, exception)
            ? $"{exception.GetType().Name}: {exception.Message}"
            : $"{exception.GetType().Name}: {exception.Message} {inner.GetType().Name}: {inner.Message}";
        // Databases can't store a zero character in text, Postgres for one.
        text = text.Replace("\0", "");
        if (text.Length > 2000) text = text[..2000];
        // Half a character, from the cut or from the message itself, can't be sent. This replaces it.
        return Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text));
    }

    private async Task RunWithLimitAsync(string name, IEnumerable<EventHandlerRegistration> handlers,
        StoredEvent stored, TContext store, IDbContextTransaction transaction, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_options.HandlerTimeout);
        try
        {
            await RunHandlersAsync(name, handlers, stored, store, transaction, limit.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (TimedOut())
        {
            throw new HandlerTimeoutException(_options.HandlerTimeout, e);
        }

        // Also if the handler finished in spite of being cancelled: it may have left work out.
        if (TimedOut()) throw new HandlerTimeoutException(_options.HandlerTimeout, null);

        bool TimedOut() => limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
    }

    private sealed class HandlerTimeoutException(TimeSpan limit, Exception? inner)
        : TimeoutException($"The handler took longer than its limit of {limit}.", inner);

    private async Task RunHandlersAsync(string name, IEnumerable<EventHandlerRegistration> handlers, StoredEvent stored,
        TContext store, IDbContextTransaction transaction, CancellationToken cancellationToken)
    {
        var domainEvent = _serializer.Deserialize(stored.Type, stored.Payload) ??
                          throw new InvalidOperationException($"The serializer does not know the event '{stored.Type}'.");

        await using var scope = _scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var connection = store.Database.GetDbConnection();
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

    private sealed class Reader(ILookup<string, EventHandlerRegistration> handlers, int version)
    {
        public ILookup<string, EventHandlerRegistration> Handlers => handlers;
        public int Version => version;

        /// <summary>When this copy last looked for newly saved events. Several keys at once share it, which is fine.</summary>
        public long LookedAt;
    }
}
