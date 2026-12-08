using System.Linq.Expressions;

namespace SquidLabs.Tentacles.Domain.Specification;

/// <summary>
///     Base class for specifications. Build the query in the constructor:
///     <code>
/// public sealed class StylesInSeason : Specification&lt;Style&gt;
/// {
///     public StylesInSeason(SeasonId season)
///     {
///         Where(s =&gt; s.SeasonId == season);
///         OrderBy(s =&gt; s.Name);
///         ReadOnly();
///     }
/// }
/// </code>
///     Combine specifications with <see cref="And" />, <see cref="Or" /> and <see cref="Not" />.
/// </summary>
public abstract class Specification<T> : ISpecification<T>
{
    private readonly List<Expression<Func<T, object?>>> _includes = [];
    private readonly List<string> _includePaths = [];
    private readonly List<OrderExpression<T>> _ordering = [];
    private Func<T, bool>? _compiled;

    public Expression<Func<T, bool>>? Criteria { get; private set; }
    public IReadOnlyList<Expression<Func<T, object?>>> Includes => _includes;
    public IReadOnlyList<string> IncludePaths => _includePaths;
    public IReadOnlyList<OrderExpression<T>> Ordering => _ordering;
    public int? Skip { get; private set; }
    public int? Take { get; private set; }
    public bool AsTracking { get; private set; } = true;

    public bool IsSatisfiedBy(T candidate)
    {
        if (Criteria is null) return true;
        _compiled ??= Criteria.Compile();
        return _compiled(candidate);
    }

    /// <summary>Adds a filter. Several calls are combined with AND.</summary>
    protected void Where(Expression<Func<T, bool>> criteria)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        Criteria = Criteria is null ? criteria : ExpressionCombiner.AndAlso(Criteria, criteria);
        _compiled = null;
    }

    protected void Include(Expression<Func<T, object?>> navigation) => _includes.Add(navigation);

    protected void Include(string navigationPath) => _includePaths.Add(navigationPath);

    protected void OrderBy(Expression<Func<T, object?>> key) => _ordering.Add(new OrderExpression<T>(key, false));

    protected void OrderByDescending(Expression<Func<T, object?>> key) =>
        _ordering.Add(new OrderExpression<T>(key, true));

    /// <summary>Returns one page. <paramref name="page" /> starts at 1.</summary>
    protected void Page(int page, int pageSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        Skip = (page - 1) * pageSize;
        Take = pageSize;
    }

    /// <summary>Marks the query read-only, so results are not change-tracked.</summary>
    protected void ReadOnly() => AsTracking = false;

    /// <summary>Both filters must match. Includes, ordering and paging come from this specification.</summary>
    public Specification<T> And(ISpecification<T> other) => Combine(other, ExpressionCombiner.AndAlso);

    /// <summary>Either filter may match. Includes, ordering and paging come from this specification.</summary>
    public Specification<T> Or(ISpecification<T> other) => Combine(other, ExpressionCombiner.OrElse);

    /// <summary>The filter must not match. Includes, ordering and paging come from this specification.</summary>
    public Specification<T> Not()
    {
        var copy = CopyShape();
        copy.Criteria = Criteria is null ? _ => false : ExpressionCombiner.Not(Criteria);
        return copy;
    }

    private Specification<T> Combine(ISpecification<T> other,
        Func<Expression<Func<T, bool>>, Expression<Func<T, bool>>, Expression<Func<T, bool>>> combine)
    {
        ArgumentNullException.ThrowIfNull(other);
        var copy = CopyShape();
        copy.Criteria = (Criteria, other.Criteria) switch
        {
            (null, null) => null,
            (null, var right) => combine(_ => true, right!),
            (var left, null) => combine(left, _ => true),
            var (left, right) => combine(left, right)
        };
        return copy;
    }

    private Composite CopyShape()
    {
        var copy = new Composite { Skip = Skip, Take = Take, AsTracking = AsTracking };
        copy._includes.AddRange(_includes);
        copy._includePaths.AddRange(_includePaths);
        copy._ordering.AddRange(_ordering);
        return copy;
    }

    private sealed class Composite : Specification<T>;
}
