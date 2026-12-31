using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Dispatch;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.Readers;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.EventStore;

/// <summary>
///     Declares the application's event types in <typeparamref name="TContext" />'s event store, checks the store's settings
///     and registers its readers. Runs before any other hosted service starts, so before the application takes requests;
///     if it fails, the application doesn't start. Apply migrations before starting the host.
/// </summary>
public sealed class EventStoreStartup<TContext>(
    IServiceScopeFactory scopes,
    EventDeclarations declarations,
    IEnumerable<EventReader<TContext>> readers,
    IEnumerable<EventHandlerRegistration> outboxHandlers,
    IEventSerializer serializer,
    EventReaderOptions? readerOptions = null,
    ILogger<EventStoreStartup<TContext>>? logger = null) : IHostedLifecycleService where TContext : DbContext
{
    /// <summary>Does the work. Tests and tools that don't run a host can call it directly.</summary>
    public async Task DeclareAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TContext>();
        var schema = EventStoreScripts.SchemaOf(context);
        EventStoreRecord.EnsureDistinctNames(context.Model);

        var names = declarations.Types.Select(serializer.GetName).ToArray();
        var sql = $"select {schema}.event_declare({{0}})";
        await context.Database.ExecuteSqlRawAsync(sql, [names], cancellationToken).ConfigureAwait(false);

        if (readers.Any()) await CheckLimitsAsync(context, cancellationToken).ConfigureAwait(false);
        foreach (var reader in readers)
        {
            var unknown = reader.Handlers.Select(h => h.EventType).FirstOrDefault(t => !declarations.Types.Contains(t));
            if (unknown is not null)
                throw new InvalidOperationException(
                    $"Event reader '{reader.Name}' handles '{unknown.FullName}', which isn't declared in the event store " +
                    $"of {typeof(TContext).Name}.");
            EnsureHandledOnce(context, reader);
            await context.RegisterEventReaderAsync(reader.Name, reader.Start, reader.TypeNames(serializer),
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task CheckLimitsAsync(TContext context, CancellationToken cancellationToken)
    {
        var options = readerOptions ?? new EventReaderOptions();
        options.Validate();
        var idle = TimeSpan.FromMilliseconds((await context.Database.SqlQueryRaw<int>(
                "select setting::int as \"Value\" from pg_catalog.pg_settings where name = 'idle_in_transaction_session_timeout'")
            .ToListAsync(cancellationToken).ConfigureAwait(false)).Single());

        if (idle == TimeSpan.Zero)
            logger?.LogWarning(
                "Postgres has no idle_in_transaction_session_timeout for {Context}. If a copy of the application freezes, its event readers stop in every copy",
                typeof(TContext).Name);
        else if (options.HandlerTimeout >= idle)
            throw new InvalidOperationException(
                $"The event readers' HandlerTimeout ({options.HandlerTimeout}) must be shorter than Postgres's " +
                $"idle_in_transaction_session_timeout ({idle}).");
    }

    /// <summary>With both the outbox and the store, a domain event goes to both. A handler must only listen to one.</summary>
    private void EnsureHandledOnce(TContext context, EventReader<TContext> reader)
    {
        var interceptors = context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.Interceptors;
        if (interceptors?.OfType<DomainEventOutboxInterceptor>().Any() != true) return;

        var twice = reader.Handlers.FirstOrDefault(h =>
            outboxHandlers.Any(o => o.HandlerType == h.HandlerType && o.EventType == h.EventType));
        if (twice is not null)
            throw new InvalidOperationException(
                $"'{twice.HandlerType.Name}' would handle each '{twice.EventType.Name}' twice: in event reader " +
                $"'{reader.Name}' and through the outbox. Remove it from one of them.");
    }

    Task IHostedLifecycleService.StartingAsync(CancellationToken cancellationToken) => DeclareAsync(cancellationToken);

    Task IHostedService.StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    Task IHostedLifecycleService.StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    Task IHostedLifecycleService.StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    Task IHostedService.StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    Task IHostedLifecycleService.StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
