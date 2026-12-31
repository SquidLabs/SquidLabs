using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Dispatch;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Readers;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.EventStore;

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
    IEventStoreDatabase database,
    EventReaderOptions? readerOptions = null) : IHostedLifecycleService where TContext : DbContext
{
    /// <summary>Does the work. Tests and tools that don't run a host can call it directly.</summary>
    public async Task DeclareAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TContext>();
        EventStoreRecord.EnsureDistinctNames(context.Model);

        var names = declarations.Types.Select(serializer.GetName).ToArray();
        await database.DeclareEventsAsync(context, names, cancellationToken).ConfigureAwait(false);

        if (readers.Any())
        {
            var options = readerOptions ?? new EventReaderOptions();
            options.Validate();
            await database.CheckReaderOptionsAsync(context, options, cancellationToken).ConfigureAwait(false);
        }

        foreach (var reader in readers)
        {
            var unknown = reader.Handlers.Select(h => h.EventType).FirstOrDefault(t => !declarations.Types.Contains(t));
            if (unknown is not null)
                throw new InvalidOperationException(
                    $"Event reader '{reader.Name}' handles '{unknown.FullName}', which isn't declared in the event store " +
                    $"of {typeof(TContext).Name}.");
            EnsureHandledOnce(context, reader);
            await database.RegisterReaderAsync(context, reader.Name, reader.Start, reader.TypeNames(serializer),
                cancellationToken).ConfigureAwait(false);
        }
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
