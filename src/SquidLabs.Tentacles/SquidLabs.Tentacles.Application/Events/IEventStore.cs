using SquidLabs.Tentacles.Domain.Events;
using SquidLabs.Tentacles.Domain.Objects;

namespace SquidLabs.Tentacles.Application.Events;

/// <summary>
///     Writes an event for a record without loading its aggregate. The event is stored with the current unit of
///     work and gets the record's next order number, exactly as if the aggregate had raised it.
/// </summary>
/// <remarks>
///     Events raised by an aggregate that is being saved are written by themselves; don't append those. If one save
///     both raises and appends events for a record, they are numbered in the order they were created.
/// </remarks>
public interface IEventStore
{
    /// <param name="recordId">The aggregate's id, of the same type as its <c>Id</c> property.</param>
    /// <param name="domainEvent">The event. Its type must be declared.</param>
    void Append<TAggregate>(object recordId, IDomainEvent domainEvent) where TAggregate : class, IAggregateRoot;
}
