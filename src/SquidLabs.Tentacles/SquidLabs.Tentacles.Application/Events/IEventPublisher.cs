namespace SquidLabs.Tentacles.Application.Events;

/// <summary>
///     Publishes integration events through the outbox. The event is stored with the current unit of work, so it
///     is sent only if <c>IUnitOfWork.SaveChangesAsync</c> commits, and always if it does.
/// </summary>
public interface IEventPublisher
{
    void Publish(IIntegrationEvent integrationEvent);
}
