using SquidLabs.Tentacles.Domain.Events;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;

/// <summary>Turns domain events into outbox rows and back.</summary>
public interface IDomainEventSerializer
{
    /// <summary>The stable name stored in <see cref="OutboxMessage.Type" />.</summary>
    string GetName(Type eventType);

    string Serialize(IDomainEvent domainEvent);

    /// <summary>Rebuilds an event from its stored name and payload, or returns null for an unknown name.</summary>
    IDomainEvent? Deserialize(string name, string payload);
}
