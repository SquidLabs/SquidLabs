using Microsoft.EntityFrameworkCore;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Dispatch;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Readers;

/// <summary>A registered reader of <typeparamref name="TContext" />'s event store.</summary>
public sealed class EventReader<TContext> where TContext : DbContext
{
    internal EventReader(string name, int version, EventReaderStart start, IReadOnlyList<EventHandlerRegistration> handlers)
    {
        Name = name;
        Version = version;
        Start = start;
        Handlers = handlers;
    }

    /// <summary>The name its bookmark is stored under. Another name is another reader, with a bookmark of its own.</summary>
    public string Name { get; }

    /// <summary>Goes up when the reader starts or stops handling an event type.</summary>
    public int Version { get; }

    public EventReaderStart Start { get; }

    internal IReadOnlyList<EventHandlerRegistration> Handlers { get; }

    internal string[] TypeNames(IEventSerializer serializer) =>
        Handlers.Select(h => serializer.GetName(h.EventType)).Distinct().ToArray();
}
