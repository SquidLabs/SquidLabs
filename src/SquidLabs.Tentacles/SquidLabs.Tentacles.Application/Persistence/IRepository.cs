using SquidLabs.Tentacles.Domain.Objects;

namespace SquidLabs.Tentacles.Application.Persistence;

/// <summary>
///     Loads and stores whole aggregates. There is no Update method: changes to a loaded aggregate are tracked
///     and written by <see cref="IUnitOfWork.SaveChangesAsync" />.
/// </summary>
public interface IRepository<TAggregate, in TId>
    where TAggregate : AggregateRoot<TId>
    where TId : notnull, IEquatable<TId>
{
    Task<TAggregate?> GetAsync(TId id, CancellationToken cancellationToken = default);
    void Add(TAggregate aggregate);
    void Remove(TAggregate aggregate);
}
