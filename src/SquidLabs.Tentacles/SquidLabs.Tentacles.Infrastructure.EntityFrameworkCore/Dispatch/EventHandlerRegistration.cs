using System.Reflection;
using SquidLabs.Tentacles.Application.Events;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Dispatch;

/// <summary>
///     One event handler known to the dispatchers: which event it handles, and which DbContext (if any) records
///     its inbox and commits its work.
/// </summary>
public sealed class EventHandlerRegistration
{
    private static readonly MethodInfo InvokeMethod =
        typeof(EventHandlerRegistration).GetMethod(nameof(InvokeTyped), BindingFlags.NonPublic | BindingFlags.Static)!;

    private readonly Func<object, object, CancellationToken, Task> _invoke;

    public EventHandlerRegistration(Type handlerType, Type eventType, Type? contextType)
    {
        ArgumentNullException.ThrowIfNull(handlerType);
        ArgumentNullException.ThrowIfNull(eventType);
        if (!typeof(IEventHandler<>).MakeGenericType(eventType).IsAssignableFrom(handlerType))
            throw new ArgumentException($"'{handlerType.Name}' does not handle '{eventType.Name}'.", nameof(handlerType));

        HandlerType = handlerType;
        EventType = eventType;
        ContextType = contextType;
        Name = handlerType.FullName!;
        _invoke = InvokeMethod.MakeGenericMethod(eventType)
            .CreateDelegate<Func<object, object, CancellationToken, Task>>();
    }

    public Type HandlerType { get; }
    public Type EventType { get; }

    /// <summary>The DbContext with the inbox, or null for a handler without duplicate protection.</summary>
    public Type? ContextType { get; }

    /// <summary>The name stored in the inbox: the handler's full type name.</summary>
    public string Name { get; }

    /// <summary>Calls the handler with the event.</summary>
    public Task InvokeAsync(object handler, object @event, CancellationToken cancellationToken) =>
        _invoke(handler, @event, cancellationToken);

    private static Task InvokeTyped<TEvent>(object handler, object @event, CancellationToken cancellationToken)
        where TEvent : class =>
        ((IEventHandler<TEvent>)handler).HandleAsync((TEvent)@event, cancellationToken);
}
