using Microsoft.EntityFrameworkCore;
using SquidLabs.Tentacles.Application.Events;
using SquidLabs.Tentacles.Domain.Events;
using SquidLabs.Tentacles.Domain.Objects;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.EventStore;

/// <summary>
///     <see cref="IEventStore" /> that adds events to <typeparamref name="TContext" />'s event store. They are written by
///     the next SaveChanges on that context, in the same transaction.
/// </summary>
public sealed class EventStore<TContext>(TContext context, IEventSerializer serializer, EventDeclarations declarations)
    : IEventStore where TContext : DbContext
{
    public void Append<TAggregate>(object recordId, IDomainEvent domainEvent)
        where TAggregate : class, IAggregateRoot
    {
        ArgumentNullException.ThrowIfNull(recordId);
        ArgumentNullException.ThrowIfNull(domainEvent);
        var aggregateType = context.Model.FindEntityType(typeof(TAggregate)) ??
                            throw new InvalidOperationException(
                                $"'{typeof(TAggregate).Name}' is not in the model of {typeof(TContext).Name}.");

        var entry = EventStoreRecord.CreateEntry(serializer, aggregateType, recordId, domainEvent,
            declarations.PartitionKeyOf(domainEvent));
        foreach (var pending in context.ChangeTracker.Entries<EventStoreEntry>())
            if (pending.State == EntityState.Added && pending.Entity.RecordType == entry.RecordType &&
                pending.Entity.RecordId == entry.RecordId)
                EventStoreInterceptor.EnsureIncreasing(pending.Entity.EventId, domainEvent);

        context.Set<EventStoreEntry>().Add(entry);
    }
}
