using Microsoft.EntityFrameworkCore;
using SquidLabs.Tentacles.Application.Events;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;

/// <summary>
///     <see cref="IEventPublisher" /> that adds integration events to <typeparamref name="TContext" />'s outbox.
///     They are written by the next SaveChanges on that context, in the same transaction.
/// </summary>
public sealed class OutboxEventPublisher<TContext>(TContext context, IEventSerializer serializer) : IEventPublisher
    where TContext : DbContext
{
    public void Publish(IIntegrationEvent integrationEvent)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        var outbox = context.Set<OutboxMessage>();
        if (outbox.Local.Any(m => m.Id == integrationEvent.EventId)) return;
        outbox.Add(OutboxMessage.Create(serializer, integrationEvent.EventId, integrationEvent.OccurredAt,
            integrationEvent));
    }
}
