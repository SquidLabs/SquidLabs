using SquidLabs.Tentacles.Domain.Events;

namespace SquidLabs.Tentacles.Domain.Objects;

/// <summary>
///     A DDD aggregate root: the consistency boundary that commands load, change and save as one unit.
/// </summary>
/// <remarks>
///     This interface is not generic so infrastructure (for example the EF Core outbox interceptor) can find
///     every tracked aggregate regardless of its id type.
/// </remarks>
public interface IAggregateRoot
{
    /// <summary>
    ///     Optimistic concurrency version. Infrastructure increments it on every save that changes the aggregate
    ///     and rejects a save whose version no longer matches the stored one.
    /// </summary>
    int Version { get; }

    /// <summary>Domain events raised since the aggregate was loaded or last saved.</summary>
    IReadOnlyCollection<IDomainEvent> DomainEvents { get; }

    /// <summary>Clears the pending domain events. Called by infrastructure after a successful save.</summary>
    void ClearDomainEvents();
}
