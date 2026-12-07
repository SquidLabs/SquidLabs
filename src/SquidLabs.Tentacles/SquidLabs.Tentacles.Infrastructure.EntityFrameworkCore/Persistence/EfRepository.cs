using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using SquidLabs.Tentacles.Application.Persistence;
using SquidLabs.Tentacles.Domain.Objects;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Persistence;

/// <summary>
///     Base repository. Override <see cref="Query" /> to <c>Include</c> the aggregate's child entities so the
///     whole aggregate is always loaded.
/// </summary>
public abstract class EfRepository<TContext, TAggregate, TId>(TContext context) : IRepository<TAggregate, TId>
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

    public virtual void Add(TAggregate aggregate)
    {
        Set.Add(aggregate);
    }

    public virtual void Remove(TAggregate aggregate)
    {
        Set.Remove(aggregate);
    }
}
