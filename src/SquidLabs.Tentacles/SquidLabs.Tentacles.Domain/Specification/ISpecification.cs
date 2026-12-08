using System.Linq.Expressions;

namespace SquidLabs.Tentacles.Domain.Specification;

/// <summary>Marker for specifications.</summary>
public interface ISpecification
{
}

/// <summary>
///     The specification pattern: a named, reusable query over <typeparamref name="T" />. It holds a filter as an
///     expression tree, so EF Core (including Npgsql's jsonb support) can translate it to SQL, plus the includes,
///     ordering and paging a query needs. The same filter can be checked in memory with
///     <see cref="IsSatisfiedBy" />.
/// </summary>
public interface ISpecification<T> : ISpecification
{
    /// <summary>The filter, or null for "everything".</summary>
    Expression<Func<T, bool>>? Criteria { get; }

    /// <summary>Navigations to load with the results.</summary>
    IReadOnlyList<Expression<Func<T, object?>>> Includes { get; }

    /// <summary>Navigations to load, as dotted paths (for nested includes such as <c>"Lines.Material"</c>).</summary>
    IReadOnlyList<string> IncludePaths { get; }

    /// <summary>Sort keys, applied in order.</summary>
    IReadOnlyList<OrderExpression<T>> Ordering { get; }

    int? Skip { get; }
    int? Take { get; }

    /// <summary>False for read-only queries, so EF Core doesn't track the results.</summary>
    bool AsTracking { get; }

    /// <summary>Checks one object against <see cref="Criteria" /> in memory.</summary>
    bool IsSatisfiedBy(T candidate);
}

/// <summary>One sort key of a specification.</summary>
public sealed record OrderExpression<T>(Expression<Func<T, object?>> KeySelector, bool Descending);
