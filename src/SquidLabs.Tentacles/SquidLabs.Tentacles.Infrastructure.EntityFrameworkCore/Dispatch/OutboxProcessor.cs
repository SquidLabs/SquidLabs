using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Inbox;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Dispatch;

/// <summary>
///     Delivers <typeparamref name="TContext" />'s outbox to the registered event handlers.
///     <see cref="OutboxDispatcher{TContext}" /> runs it in the background; tests and tools can call it directly.
/// </summary>
/// <remarks>
///     <para>
///         Several processes can run a processor for the same outbox: each claims a batch with a short lease, so
///         a message goes to one of them at a time. Every process must register the same handlers, because a
///         message is marked processed once this process's handlers are done.
///     </para>
///     <para>
///         Messages are taken in <c>OccurredAt</c> order, but a message that fails is retried later while newer
///         ones carry on, so handlers must not rely on strict ordering.
///     </para>
/// </remarks>
public sealed class OutboxProcessor<TContext> where TContext : DbContext
{
    private readonly ILogger _logger;
    private readonly OutboxDispatcherOptions _options;
    private readonly Dictionary<string, EventHandlerRegistration[]> _handlersByName;
    private readonly IServiceScopeFactory _scopes;
    private readonly IEventSerializer _serializer;
    private readonly TimeProvider _time;
    private readonly Type[] _inboxContexts;

    public OutboxProcessor(IServiceScopeFactory scopes, IEventSerializer serializer,
        IEnumerable<EventHandlerRegistration> registrations, IOptionsMonitor<OutboxDispatcherOptions> options,
        ILogger<OutboxProcessor<TContext>> logger, TimeProvider? time = null)
    {
        _scopes = scopes;
        _serializer = serializer;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _options = options.Get(OptionsName);
        var all = registrations.ToList();
        _handlersByName = all.GroupBy(r => serializer.GetName(r.EventType), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        _inboxContexts = all.Select(r => r.ContextType).OfType<Type>().Distinct().ToArray();
    }

    /// <summary>The options name used for this outbox's settings.</summary>
    public static string OptionsName => typeof(TContext).FullName!;

    internal OutboxDispatcherOptions Options => _options;

    /// <summary>Claims one batch and delivers it. Returns how many messages were claimed.</summary>
    public async Task<int> ProcessBatchAsync(CancellationToken cancellationToken = default)
    {
        var lockId = Guid.CreateVersion7();
        var now = _time.GetUtcNow();
        var lockedUntil = now + _options.LeaseDuration;

        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TContext>();
        var outbox = db.Set<OutboxMessage>();

        var due = outbox
            .Where(m => m.ProcessedAt == null && m.FailedAt == null &&
                        (m.NextAttemptAt == null || m.NextAttemptAt <= now) &&
                        (m.LockedUntil == null || m.LockedUntil < now))
            .OrderBy(m => m.OccurredAt)
            .Take(_options.BatchSize)
            .Select(m => m.Id);

        // The lease condition is repeated outside the subquery, so when two processors race for the same rows the
        // database re-checks it on the row the first one updated, and the second one skips it.
        var claimed = await outbox
            .Where(m => due.Contains(m.Id) && (m.LockedUntil == null || m.LockedUntil < now))
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.LockedBy, lockId)
                .SetProperty(m => m.LockedUntil, lockedUntil), cancellationToken).ConfigureAwait(false);
        if (claimed == 0) return 0;

        var messages = await outbox.AsNoTracking()
            .Where(m => m.LockedBy == lockId && m.ProcessedAt == null)
            .OrderBy(m => m.OccurredAt)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        foreach (var message in messages)
        {
            var errors = await DeliverAsync(message, cancellationToken).ConfigureAwait(false);
            await CompleteAsync(outbox, message, lockId, errors, cancellationToken).ConfigureAwait(false);
        }

        return claimed;
    }

    /// <summary>Deletes processed messages and old inbox records, per the retention settings.</summary>
    public async Task CleanupAsync(CancellationToken cancellationToken = default)
    {
        var now = _time.GetUtcNow();
        var processedBefore = now - _options.ProcessedRetention;
        var inboxBefore = now - _options.InboxRetention;

        await using var scope = _scopes.CreateAsyncScope();
        var removed = await scope.ServiceProvider.GetRequiredService<TContext>().Set<OutboxMessage>()
            .Where(m => m.ProcessedAt != null && m.ProcessedAt < processedBefore)
            .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);

        foreach (var contextType in _inboxContexts)
        {
            var db = (DbContext)scope.ServiceProvider.GetRequiredService(contextType);
            removed += await db.Set<InboxRecord>().Where(r => r.ProcessedAt < inboxBefore)
                .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        }

        if (removed > 0) _logger.LogDebug("Outbox cleanup removed {Count} rows", removed);
    }

    private async Task<List<string>> DeliverAsync(OutboxMessage message, CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        if (!_handlersByName.TryGetValue(message.Type, out var handlers)) return errors;

        object? @event;
        try
        {
            @event = _serializer.Deserialize(message.Type, message.Payload);
        }
        catch (Exception e)
        {
            errors.Add($"Could not read the payload of '{message.Type}': {e.Message}");
            return errors;
        }

        if (@event is null)
        {
            errors.Add($"The serializer does not know the event '{message.Type}'.");
            return errors;
        }

        foreach (var handler in handlers)
            try
            {
                await DeliverToAsync(handler, message, @event, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(e, "Handler {Handler} failed for event {EventType} {EventId} (attempt {Attempt})",
                    handler.Name, message.Type, message.Id, message.Attempts + 1);
                errors.Add($"{handler.Name}: {e.GetType().Name}: {e.Message}");
            }

        return errors;
    }

    private async Task DeliverToAsync(EventHandlerRegistration registration, OutboxMessage message, object @event,
        CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = registration.ContextType is null
            ? null
            : (DbContext)services.GetRequiredService(registration.ContextType);

        if (db is not null)
        {
            var inbox = db.Set<InboxRecord>();
            if (await inbox.AnyAsync(r => r.EventId == message.Id && r.Handler == registration.Name,
                    cancellationToken).ConfigureAwait(false))
                return;
            inbox.Add(new InboxRecord
            {
                EventId = message.Id, Handler = registration.Name, ProcessedAt = _time.GetUtcNow()
            });
        }

        try
        {
            var handler = services.GetRequiredService(registration.HandlerType);
            await registration.InvokeAsync(handler, @event, cancellationToken).ConfigureAwait(false);
            // Commits the inbox record together with anything the handler left unsaved. If the handler saved
            // itself, the record went in with its changes and this is a no-op.
            if (db is not null) await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException) when (db is not null)
        {
            // If another processor handled this event at the same time and committed first, our changes rolled
            // back on the inbox key and there is nothing left to do. Anything else is a real failure.
            if (!await IsRecordedAsync(registration, message.Id, cancellationToken).ConfigureAwait(false)) throw;
            _logger.LogDebug("Handler {Handler} already processed event {EventId}", registration.Name, message.Id);
        }
    }

    private async Task<bool> IsRecordedAsync(EventHandlerRegistration registration, Guid eventId,
        CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = (DbContext)scope.ServiceProvider.GetRequiredService(registration.ContextType!);
        return await db.Set<InboxRecord>()
            .AnyAsync(r => r.EventId == eventId && r.Handler == registration.Name, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task CompleteAsync(DbSet<OutboxMessage> outbox, OutboxMessage message, Guid lockId,
        List<string> errors, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var mine = outbox.Where(m => m.Id == message.Id && m.LockedBy == lockId);

        if (errors.Count == 0)
        {
            await mine.ExecuteUpdateAsync(s => s
                .SetProperty(m => m.ProcessedAt, now)
                .SetProperty(m => m.LastError, (string?)null)
                .SetProperty(m => m.LockedBy, (Guid?)null)
                .SetProperty(m => m.LockedUntil, (DateTimeOffset?)null), cancellationToken).ConfigureAwait(false);
            return;
        }

        var attempts = message.Attempts + 1;
        var failed = attempts >= _options.MaxAttempts;
        var error = string.Join(Environment.NewLine, errors);
        if (error.Length > 4000) error = error[..4000];
        DateTimeOffset? failedAt = failed ? now : null;
        DateTimeOffset? nextAttempt = failed ? null : now + _options.RetryDelay(attempts);

        if (failed)
            _logger.LogError("Event {EventType} {EventId} failed {Attempts} times and will not be retried: {Error}",
                message.Type, message.Id, attempts, error);

        await mine.ExecuteUpdateAsync(s => s
            .SetProperty(m => m.Attempts, attempts)
            .SetProperty(m => m.LastError, error)
            .SetProperty(m => m.FailedAt, failedAt)
            .SetProperty(m => m.NextAttemptAt, nextAttempt)
            .SetProperty(m => m.LockedBy, (Guid?)null)
            .SetProperty(m => m.LockedUntil, (DateTimeOffset?)null), cancellationToken).ConfigureAwait(false);
    }
}
