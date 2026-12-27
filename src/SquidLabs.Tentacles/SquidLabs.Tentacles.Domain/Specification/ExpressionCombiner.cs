using System.Linq.Expressions;

namespace SquidLabs.Tentacles.Domain.Specification;

/// <summary>
///     Combines filter expressions into one lambda with a single parameter, so query providers such as EF Core
///     can translate the result (an <c>Invoke</c> of another lambda would not translate).
/// </summary>
internal static class ExpressionCombiner
{
    public static Expression<Func<T, bool>> AndAlso<T>(Expression<Func<T, bool>> left,
        Expression<Func<T, bool>> right) => Merge(left, right, Expression.AndAlso);

    public static Expression<Func<T, bool>> OrElse<T>(Expression<Func<T, bool>> left,
        Expression<Func<T, bool>> right) => Merge(left, right, Expression.OrElse);

    public static Expression<Func<T, bool>> Not<T>(Expression<Func<T, bool>> criteria) =>
        Expression.Lambda<Func<T, bool>>(Expression.Not(criteria.Body), criteria.Parameters);

    private static Expression<Func<T, bool>> Merge<T>(Expression<Func<T, bool>> left,
        Expression<Func<T, bool>> right, Func<Expression, Expression, BinaryExpression> merge)
    {
        var parameter = left.Parameters[0];
        var rightBody = new ReplaceParameter(right.Parameters[0], parameter).Visit(right.Body);
        return Expression.Lambda<Func<T, bool>>(merge(left.Body, rightBody), parameter);
    }

    private sealed class ReplaceParameter(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : node;
    }
}
