using Microsoft.EntityFrameworkCore.ChangeTracking;
using SquidLabs.Tentacles.Domain.Events;
using SquidLabs.Tentacles.Domain.Objects;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;

/// <summary>Writes the domain events of saved aggregates to the outbox, and wakes the dispatchers after the save.</summary>
public sealed class DomainEventOutboxInterceptor(IEventSerializer serializer, OutboxSignal? signal = null)
    : DomainEventInterceptor<OutboxMessage>
{
    protected override OutboxMessage CreateRecord(EntityEntry<IAggregateRoot> aggregate, IDomainEvent domainEvent) =>
        OutboxMessage.Create(serializer, domainEvent.EventId, domainEvent.OccurredAt, domainEvent,
            aggregate.Entity.GetType().Name, aggregate.Property("Id").CurrentValue?.ToString());

    protected override Guid GetEventId(OutboxMessage record) => record.Id;

    protected override void OnSaved() => signal?.Notify();
}
