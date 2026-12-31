using Microsoft.EntityFrameworkCore;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Dispatch;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Readers;

/// <summary>A registered reader of <typeparamref name="TContext" />'s event store.</summary>
public sealed class EventReader<TContext> where TContext : DbContext
{
    internal EventReader(string name, int version, EventReaderStart start, IReadOnlyList<EventHandlerRegistration> handlers,
        int keysAtOnce)
    {
        Name = name;
        Version = version;
        Start = start;
        Handlers = handlers;
        KeysAtOnce = keysAtOnce;
    }

    /// <summary>The name its bookmark is stored under. Another name is another reader, with a bookmark of its own.</summary>
    public string Name { get; }

    /// <summary>Goes up when the reader starts or stops handling an event type.</summary>
    public int Version { get; }

    public EventReaderStart Start { get; }

    /// <summary>How many partition keys one copy of the application handles at the same time.</summary>
    public int KeysAtOnce { get; }

    internal IReadOnlyList<EventHandlerRegistration> Handlers { get; }

    internal string[] TypeNames(IEventSerializer serializer) =>
        Handlers.Select(h => serializer.GetName(h.EventType)).Distinct().ToArray();
}
