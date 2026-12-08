using Microsoft.EntityFrameworkCore;
using SquidLabs.Tentacles.Domain.Specification;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore;

/// <summary>
///     Applies a specification to an EF Core query. Works on any queryable, so query handlers can use it on read
///     models as well as aggregates: <c>db.Set&lt;StyleListItem&gt;().Apply(new StylesInSeason(id))</c>.
/// </summary>
public static class SpecificationEvaluator
{
    /// <param name="query">The query to filter.</param>
    /// <param name="specification">The specification to apply.</param>
    /// <param name="forCount">Skip includes, ordering and paging, for counting all matches.</param>
    public static IQueryable<T> Apply<T>(this IQueryable<T> query, ISpecification<T> specification,
        bool forCount = false) where T : class
    {
        ArgumentNullException.ThrowIfNull(specification);

        if (specification.Criteria is not null) query = query.Where(specification.Criteria);
        if (forCount) return query;

        if (!specification.AsTracking) query = query.AsNoTracking();
        foreach (var include in specification.Includes) query = query.Include(include);
        foreach (var path in specification.IncludePaths) query = query.Include(path);

        IOrderedQueryable<T>? ordered = null;
        foreach (var order in specification.Ordering)
            ordered = (ordered, order.Descending) switch
            {
                (null, false) => query.OrderBy(order.KeySelector),
                (null, true) => query.OrderByDescending(order.KeySelector),
                (_, false) => ordered.ThenBy(order.KeySelector),
                (_, true) => ordered.ThenByDescending(order.KeySelector)
            };
        if (ordered is not null) query = ordered;

        if (specification.Skip is { } skip) query = query.Skip(skip);
        if (specification.Take is { } take) query = query.Take(take);
        return query;
    }
}
