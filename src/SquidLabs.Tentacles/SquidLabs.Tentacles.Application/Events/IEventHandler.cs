namespace SquidLabs.Tentacles.Application.Events;

/// <summary>
///     Handles a domain event or an integration event after the change that raised it has committed.
/// </summary>
/// <remarks>
///     <para>
///         Delivery is at least once: a crash or a retry can hand the same event to a handler again. When the
///         handler is registered with a DbContext that maps the inbox, the dispatcher records each delivery in that
///         DbContext, in the same transaction as the handler's own changes, and skips events the handler has
///         already processed. Handlers with side effects outside that database (email, HTTP) should still be
///         safe to repeat, for example by passing <c>EventId</c> on as an idempotency key.
///     </para>
///     <para>
///         The dispatcher saves the handler's DbContext after the handler returns, so a handler can either save
///         through <c>IUnitOfWork</c> itself or leave its changes for the dispatcher to commit.
///     </para>
/// </remarks>
public interface IEventHandler<in TEvent> where TEvent : class
{
    Task HandleAsync(TEvent @event, CancellationToken cancellationToken);
}
