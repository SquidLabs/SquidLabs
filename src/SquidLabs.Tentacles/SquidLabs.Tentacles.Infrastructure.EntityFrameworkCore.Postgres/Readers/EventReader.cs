using Microsoft.EntityFrameworkCore;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Dispatch;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.Readers;

/// <summary>A registered reader of <typeparamref name="TContext" />'s event store.</summary>
public sealed class EventReader<TContext> where TContext : DbContext
{
    internal EventReader(string name, EventReaderStart start, IReadOnlyList<EventHandlerRegistration> handlers)
    {
        Name = name;
        Start = start;
        Handlers = handlers;
    }

    /// <summary>The name its bookmark is stored under. Another name is another reader, with a bookmark of its own.</summary>
    public string Name { get; }

    public EventReaderStart Start { get; }

    internal IReadOnlyList<EventHandlerRegistration> Handlers { get; }

    internal string[] TypeNames(IEventSerializer serializer) =>
        Handlers.Select(h => serializer.GetName(h.EventType)).Distinct().ToArray();
}
