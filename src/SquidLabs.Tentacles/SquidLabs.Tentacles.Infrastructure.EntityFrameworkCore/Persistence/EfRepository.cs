using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using SquidLabs.Tentacles.Application.Persistence;
using SquidLabs.Tentacles.Domain.Objects;
using SquidLabs.Tentacles.Domain.Specification;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Persistence;

/// <summary>
///     Base repository with specification search. Override <see cref="Query" /> to <c>Include</c> the aggregate's child entities so the
///     whole aggregate is always loaded.
/// </summary>
public abstract class EfRepository<TContext, TAggregate, TId>(TContext context) : ISearchRepository<TAggregate, TId>
    where TContext : DbContext
    where TAggregate : AggregateRoot<TId>
    where TId : notnull, IEquatable<TId>
{
    protected TContext Context { get; } = context;

    protected DbSet<TAggregate> Set => Context.Set<TAggregate>();

    /// <summary>The query that loads a whole aggregate.</summary>
    protected virtual IQueryable<TAggregate> Query => Set;

    public virtual Task<TAggregate?> GetAsync(TId id, CancellationToken cancellationToken = default)
    {
        return Query.FirstOrDefaultAsync(IdEquals(id), cancellationToken);
    }

    /// <summary>
    ///     Builds <c>a =&gt; a.Id == id</c>. Using <c>==</c> rather than <c>Equals</c> lets EF Core translate
    ///     strongly typed ids that have a value converter.
    /// </summary>
    private static Expression<Func<TAggregate, bool>> IdEquals(TId id)
    {
        var aggregate = Expression.Parameter(typeof(TAggregate), "a");
        var property = Expression.Property(aggregate, nameof(Entity<TId>.Id));
        // Wrap the id in a closure-like constant so EF Core parameterizes it instead of inlining it.
        var value = Expression.Property(Expression.Constant(new IdHolder(id)), nameof(IdHolder.Id));
        Expression body;
        try
        {
            body = Expression.Equal(property, value);
        }
        catch (InvalidOperationException)
        {
            // The id type has no == operator; fall back to Equals.
            body = Expression.Call(property, typeof(TId).GetMethod(nameof(Equals), [typeof(TId)])!, value);
        }

        return Expression.Lambda<Func<TAggregate, bool>>(body, aggregate);
    }

    private sealed record IdHolder(TId Id);

    public virtual async Task<IReadOnlyList<TAggregate>> ListAsync(ISpecification<TAggregate> specification,
        CancellationToken cancellationToken = default)
    {
        return await Query.Apply(specification).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public virtual Task<TAggregate?> FirstOrDefaultAsync(ISpecification<TAggregate> specification,
        CancellationToken cancellationToken = default)
    {
        return Query.Apply(specification).FirstOrDefaultAsync(cancellationToken);
    }

    public virtual Task<int> CountAsync(ISpecification<TAggregate> specification,
        CancellationToken cancellationToken = default)
    {
        return Set.Apply(specification, true).CountAsync(cancellationToken);
    }

    public virtual Task<bool> AnyAsync(ISpecification<TAggregate> specification,
        CancellationToken cancellationToken = default)
    {
        return Set.Apply(specification, true).AnyAsync(cancellationToken);
    }

    public virtual void Add(TAggregate aggregate)
    {
        Set.Add(aggregate);
    }

    public virtual void Remove(TAggregate aggregate)
    {
        Set.Remove(aggregate);
    }
}
