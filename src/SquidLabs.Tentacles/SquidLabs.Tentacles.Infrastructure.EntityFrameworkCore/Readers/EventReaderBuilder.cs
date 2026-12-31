using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SquidLabs.Tentacles.Application.Events;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Dispatch;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Readers;

/// <summary>Says what a reader does with the events it reads.</summary>
public sealed class EventReaderBuilder
{
    private readonly IServiceCollection _services;
    private readonly List<EventHandlerRegistration> _handlers = [];

    internal EventReaderBuilder(IServiceCollection services) => _services = services;

    internal IReadOnlyList<EventHandlerRegistration> Handlers => _handlers;
    internal int KeysAtOnce { get; private set; } = 1;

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

    /// <summary>
    ///     How many partition keys one copy of the application handles at the same time, each on a database connection of
    ///     its own. Default 1. It makes no difference for events without a key.
    /// </summary>
    public EventReaderBuilder HandleKeysAtOnce(int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        KeysAtOnce = count;
        return this;
    }
}
