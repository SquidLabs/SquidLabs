using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SquidLabs.Tentacles.Application.Events;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Dispatch;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.Readers;

/// <summary>Says what a reader does with the events it reads.</summary>
public sealed class EventReaderBuilder
{
    private readonly IServiceCollection _services;
    private readonly List<EventHandlerRegistration> _handlers = [];

    internal EventReaderBuilder(IServiceCollection services) => _services = services;

    internal IReadOnlyList<EventHandlerRegistration> Handlers => _handlers;

    /// <summary>
    ///     Calls <typeparamref name="THandler" /> for each event type it handles. With several handlers for one event,
    ///     they run in the order they were added, in one transaction.
    /// </summary>
    public EventReaderBuilder Handle<THandler>() where THandler : class
    {
        var events = typeof(THandler).GetInterfaces()
            .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEventHandler<>))
            .Select(i => i.GetGenericArguments()[0]).ToList();
        if (events.Count == 0)
            throw new InvalidOperationException($"'{typeof(THandler).Name}' does not implement IEventHandler<T>.");

        _services.TryAddScoped<THandler>();
        _handlers.AddRange(events.Select(e => new EventHandlerRegistration(typeof(THandler), e, null)));
        return this;
    }
}
