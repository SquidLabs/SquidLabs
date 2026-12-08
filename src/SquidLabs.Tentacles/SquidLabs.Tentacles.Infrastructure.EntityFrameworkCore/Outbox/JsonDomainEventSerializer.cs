using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using SquidLabs.Tentacles.Domain.Events;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;

/// <summary>
///     System.Text.Json serializer. Event types are discovered from the assemblies passed in (so
///     <see cref="Deserialize" /> can find them) and named by <see cref="DomainEventNameAttribute" /> or their full
///     type name.
/// </summary>
public sealed class JsonDomainEventSerializer : IDomainEventSerializer
{
    private readonly ConcurrentDictionary<string, Type> _typesByName = new(StringComparer.Ordinal);
    private readonly JsonSerializerOptions _options;

    public JsonDomainEventSerializer(IEnumerable<Assembly> eventAssemblies, JsonSerializerOptions? options = null)
    {
        _options = options ?? new JsonSerializerOptions(JsonSerializerDefaults.Web);

        foreach (var type in eventAssemblies.SelectMany(a => a.GetTypes()))
        {
            if (type is not { IsClass: true, IsAbstract: false } || !typeof(IDomainEvent).IsAssignableFrom(type))
                continue;
            Register(type);
        }
    }

    public string GetName(Type eventType)
    {
        return eventType.GetCustomAttribute<DomainEventNameAttribute>()?.Name ?? eventType.FullName!;
    }

    public string Serialize(IDomainEvent domainEvent)
    {
        var type = domainEvent.GetType();
        Register(type);
        return JsonSerializer.Serialize(domainEvent, type, _options);
    }

    public IDomainEvent? Deserialize(string name, string payload)
    {
        return _typesByName.TryGetValue(name, out var type)
            ? (IDomainEvent?)JsonSerializer.Deserialize(payload, type, _options)
            : null;
    }

    private void Register(Type type)
    {
        var name = GetName(type);
        var existing = _typesByName.GetOrAdd(name, type);
        if (existing != type)
            throw new InvalidOperationException(
                $"Domain events '{existing.FullName}' and '{type.FullName}' share the name '{name}'.");
    }
}
