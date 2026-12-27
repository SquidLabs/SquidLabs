namespace SquidLabs.Tentacles.Application.Persistence;

/// <summary>
///     Commits everything a command changed in one transaction: aggregate state and the outbox rows for their
///     domain events.
/// </summary>
public interface IUnitOfWork
{
    /// <summary>Saves all pending changes.</summary>
    /// <exception cref="ConcurrencyConflictException">An aggregate was changed by someone else since it was loaded.</exception>
    Task SaveChangesAsync(CancellationToken cancellationToken = default);
}
