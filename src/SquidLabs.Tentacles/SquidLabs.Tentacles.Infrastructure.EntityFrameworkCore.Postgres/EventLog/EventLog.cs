using Microsoft.EntityFrameworkCore;
using SquidLabs.Tentacles.Application.Events;
using SquidLabs.Tentacles.Domain.Events;
using SquidLabs.Tentacles.Domain.Objects;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.EventLog;

/// <summary>
///     <see cref="IEventLog" /> that adds events to <typeparamref name="TContext" />'s event log. They are written by
///     the next SaveChanges on that context, in the same transaction.
/// </summary>
public sealed class EventLog<TContext>(TContext context, IEventSerializer serializer) : IEventLog
    where TContext : DbContext
{
    public void Append<TAggregate>(object recordId, IDomainEvent domainEvent)
        where TAggregate : class, IAggregateRoot
    {
        ArgumentNullException.ThrowIfNull(recordId);
        ArgumentNullException.ThrowIfNull(domainEvent);
        var aggregateType = context.Model.FindEntityType(typeof(TAggregate)) ??
                            throw new InvalidOperationException(
                                $"'{typeof(TAggregate).Name}' is not in the model of {typeof(TContext).Name}.");

        var entry = EventLogRecord.CreateEntry(serializer, aggregateType, recordId, domainEvent);
        foreach (var pending in context.ChangeTracker.Entries<EventLogEntry>())
            if (pending.State == EntityState.Added && pending.Entity.RecordType == entry.RecordType &&
                pending.Entity.RecordId == entry.RecordId)
                EventLogInterceptor.EnsureIncreasing(pending.Entity.EventId, domainEvent);

        context.Set<EventLogEntry>().Add(entry);
    }
}
