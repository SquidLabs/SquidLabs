using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using SquidLabs.Tentacles.Application.Events;
using SquidLabs.Tentacles.Domain.Events;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;

/// <summary>
///     System.Text.Json serializer for domain events (<see cref="IDomainEvent" />) and integration events
///     (<see cref="IIntegrationEvent" />). Event types are discovered from the assemblies passed in (so
///     <see cref="Deserialize" /> can find them) and named by <see cref="EventNameAttribute" /> or their full
///     type name.
/// </summary>
public sealed class JsonEventSerializer : IEventSerializer
{
    private readonly ConcurrentDictionary<string, Type> _typesByName = new(StringComparer.Ordinal);
    private readonly JsonSerializerOptions _options;

    public JsonEventSerializer(IEnumerable<Assembly> eventAssemblies, JsonSerializerOptions? options = null)
    {
        _options = options ?? new JsonSerializerOptions(JsonSerializerDefaults.Web);

        foreach (var type in eventAssemblies.SelectMany(a => a.GetTypes()))
        {
            if (type is not { IsClass: true, IsAbstract: false } || !IsEvent(type)) continue;
            Register(type);
        }
    }

    public string GetName(Type eventType)
    {
        return eventType.GetCustomAttribute<EventNameAttribute>()?.Name ?? eventType.FullName!;
    }

    public string Serialize(object @event)
    {
        ArgumentNullException.ThrowIfNull(@event);
        var type = @event.GetType();
        if (!IsEvent(type))
            throw new ArgumentException(
                $"'{type.Name}' is neither an IDomainEvent nor an IIntegrationEvent.", nameof(@event));
        Register(type);
        return JsonSerializer.Serialize(@event, type, _options);
    }

    public object? Deserialize(string name, string payload)
    {
        return _typesByName.TryGetValue(name, out var type)
            ? JsonSerializer.Deserialize(payload, type, _options)
            : null;
    }

    private static bool IsEvent(Type type) =>
        typeof(IDomainEvent).IsAssignableFrom(type) || typeof(IIntegrationEvent).IsAssignableFrom(type);

    /// <summary>Makes an event type known, so <see cref="Deserialize" /> can find it by its name.</summary>
    public void Register(Type type)
    {
        var name = GetName(type);
        var existing = _typesByName.GetOrAdd(name, type);
        if (existing != type)
            throw new InvalidOperationException(
                $"Events '{existing.FullName}' and '{type.FullName}' share the name '{name}'.");
    }
}
