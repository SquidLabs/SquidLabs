using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.DependencyInjection;
using SquidLabs.Tentacles.Domain.Events;
using SquidLabs.Tentacles.Domain.Objects;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.EventStore;

/// <summary>Writes the domain events of saved aggregates to the event store. The database numbers them.</summary>
public sealed class EventStoreInterceptor(IEventSerializer serializer, IServiceProvider services)
    : DomainEventInterceptor<EventStoreEntry>
{
    protected override EventStoreEntry CreateRecord(EntityEntry<IAggregateRoot> aggregate, IDomainEvent domainEvent) =>
        EventStoreRecord.CreateEntry(serializer, aggregate.Metadata, aggregate.Property("Id").CurrentValue!, domainEvent,
            DeclarationsOf(aggregate.Context.GetType())?.PartitionKeyOf(domainEvent) ?? "");

    // By context, because one interceptor serves all stores. The store may be registered on a base class.
    private EventDeclarations? DeclarationsOf(Type? context)
    {
        for (; context is not null; context = context.BaseType)
            if (services.GetKeyedService<EventDeclarations>(context) is { } declarations)
                return declarations;
        return null;
    }

    protected override Guid GetEventId(EventStoreEntry record) => record.EventId;

    protected override void Validate(EntityEntry<IAggregateRoot> aggregate)
    {
        if (aggregate.Property("Id").IsTemporary)
            throw new InvalidOperationException(
                $"'{aggregate.Metadata.ClrType.Name}' raised an event but gets its id from the database. The event " +
                "store needs the id before the save, so create it in the application.");

        var record = EventStoreRecord.Identify(aggregate.Metadata, aggregate.Property("Id").CurrentValue!);
        var pending = aggregate.Context.ChangeTracker.Entries<EventStoreEntry>()
            .ToDictionary(e => e.Entity.EventId, e => (e.Entity.RecordType, e.Entity.RecordId));
        IDomainEvent? previous = null;
        foreach (var domainEvent in aggregate.Entity.DomainEvents)
        {
            if (pending.TryGetValue(domainEvent.EventId, out var other) && other != record)
                throw new InvalidOperationException(
                    $"Event '{domainEvent.GetType().Name}' was raised for two records. Create one event for each.");
            if (previous is not null) EnsureIncreasing(previous.EventId, domainEvent);
            previous = domainEvent;
        }
    }

    /// <summary>
    ///     EF Core inserts in id order. An event that was created before the previous one, or that brings its own id,
    ///     would silently get the wrong order number.
    /// </summary>
    internal static void EnsureIncreasing(Guid previousId, IDomainEvent domainEvent)
    {
        if (domainEvent.EventId.CompareTo(previousId) <= 0)
            throw new InvalidOperationException(
                $"Event '{domainEvent.GetType().Name}' has an id that doesn't come after the previous event's id, " +
                "so it would be stored in the wrong order. Create each event where it is raised, and leave EventId " +
                "at its default.");
    }
}
