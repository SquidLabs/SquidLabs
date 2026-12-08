using SquidLabs.Tentacles.Domain.Objects;
using SquidLabs.Tentacles.Domain.Specification;

namespace SquidLabs.Tentacles.Application.Persistence;

/// <summary>
///     A repository that can also find aggregates by <see cref="ISpecification{T}" />. Use it in command handlers
///     that act on a set of aggregates; query handlers usually apply specifications to read models directly.
/// </summary>
public interface ISearchRepository<TAggregate, in TId> : IRepository<TAggregate, TId>
    where TAggregate : AggregateRoot<TId>
    where TId : notnull, IEquatable<TId>
{
    Task<IReadOnlyList<TAggregate>> ListAsync(ISpecification<TAggregate> specification,
        CancellationToken cancellationToken = default);

    Task<TAggregate?> FirstOrDefaultAsync(ISpecification<TAggregate> specification,
        CancellationToken cancellationToken = default);

    /// <summary>Counts matches, ignoring the specification's paging.</summary>
    Task<int> CountAsync(ISpecification<TAggregate> specification, CancellationToken cancellationToken = default);

    Task<bool> AnyAsync(ISpecification<TAggregate> specification, CancellationToken cancellationToken = default);
}
