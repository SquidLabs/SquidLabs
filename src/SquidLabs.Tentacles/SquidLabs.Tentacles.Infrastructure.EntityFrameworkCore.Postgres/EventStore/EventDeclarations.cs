using System.Reflection;
using SquidLabs.Tentacles.Domain.Events;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.EventStore;

/// <summary>
///     The event types an application saves to one event store. Every type needs an <c>[EventName]</c>: stored events
///     are kept, so their names must not change when a class is renamed.
/// </summary>
public sealed class EventDeclarations
{
    private readonly Dictionary<string, Type> _types = new(StringComparer.Ordinal);

    /// <summary>The declared types.</summary>
    public IReadOnlyCollection<Type> Types => _types.Values;

    public EventDeclarations Add<TEvent>() where TEvent : IDomainEvent => Add(typeof(TEvent));

    public EventDeclarations Add(Type eventType)
    {
        ArgumentNullException.ThrowIfNull(eventType);
        if (!IsEvent(eventType))
            throw new ArgumentException($"'{eventType.FullName}' is not a concrete IDomainEvent.", nameof(eventType));
        var name = eventType.GetCustomAttribute<EventNameAttribute>()?.Name ??
                   throw new ArgumentException(
                       $"Event '{eventType.FullName}' needs an [EventName] to be stored in an event store.",
                       nameof(eventType));
        if (!_types.TryAdd(name, eventType) && _types[name] != eventType)
            throw new ArgumentException(
                $"Events '{_types[name].FullName}' and '{eventType.FullName}' share the name '{name}'.",
                nameof(eventType));
        return this;
    }

    /// <summary>Declares every domain event in the assembly.</summary>
    public EventDeclarations AddFrom(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        foreach (var type in assembly.GetTypes().Where(IsEvent)) Add(type);
        return this;
    }

    /// <summary>
    ///     Lists the domain events in the assemblies that are not declared. Check that it is empty in a unit test, so
    ///     a forgotten event fails the build instead of a user's save.
    /// </summary>
    public IReadOnlyList<Type> FindUndeclared(params Assembly[] assemblies)
    {
        ArgumentNullException.ThrowIfNull(assemblies);
        return assemblies.Distinct().SelectMany(a => a.GetTypes())
            .Where(t => IsEvent(t) && !_types.ContainsValue(t))
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToList();
    }

    internal void EnsureNoClash(EventDeclarations other)
    {
        foreach (var (name, type) in other._types)
            if (_types.TryGetValue(name, out var mine) && mine != type)
                throw new InvalidOperationException(
                    $"Events '{mine.FullName}' and '{type.FullName}' in two event stores share the name '{name}'.");
    }

    private static bool IsEvent(Type type) =>
        type is { IsAbstract: false, IsInterface: false, ContainsGenericParameters: false } &&
        typeof(IDomainEvent).IsAssignableFrom(type);
}
