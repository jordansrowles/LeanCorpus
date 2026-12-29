using System.Linq.Expressions;
using Rowles.LeanCorpus.Search.Scoring;

namespace Rowles.LeanCorpus.Linq;

/// <summary>
/// What a chain of LINQ operators asks for, built up in the order they apply: filter, sort, window, project.
/// An operator that would have to run out of that order is refused.
/// </summary>
internal sealed class LinqPlan
{
    private int _currentOrderLength;

    /// <summary>Predicates over the document, all of which must hold.</summary>
    internal List<Expression> Filters { get; } = [];

    internal List<SortField> Sorts { get; } = [];

    /// <summary>The projections to run on each document, first to last.</summary>
    internal List<LambdaExpression> Projections { get; } = [];

    internal long Skip { get; private set; }

    internal long Take { get; private set; } = long.MaxValue;

    private bool HasWindow => Skip > 0 || Take < long.MaxValue;

    internal void AddFilter(LambdaExpression predicate, string method)
    {
        RequireOneParameter(predicate, method);
        RequireNoWindow(method);
        Filters.Add(OverDocument(predicate));
    }

    internal void AddProjection(LambdaExpression selector)
    {
        RequireOneParameter(selector, "Select");
        if (selector.Body != selector.Parameters[0])
            Projections.Add(selector);
    }

    /// <summary>Adds a new first order. Earlier orders still break its ties, because LINQ sorts are stable.</summary>
    internal void OrderBy(SortField sort)
    {
        Sorts.Insert(0, sort);
        _currentOrderLength = 1;
    }

    internal void ThenBy(SortField sort) => Sorts.Insert(_currentOrderLength++, sort);

    internal void AddSkip(long count)
    {
        count = Math.Max(count, 0);
        Skip += count;
        if (Take < long.MaxValue)
            Take = Math.Max(Take - count, 0);
    }

    internal void AddTake(long count) => Take = Math.Min(Take, Math.Max(count, 0));

    internal void RequireNoWindow(string method)
    {
        if (HasWindow)
            throw new NotSupportedException(
                $"'{method}' cannot follow Skip or Take in a LeanCorpus LINQ query. Move it before them, or call .AsEnumerable() first to finish in memory.");
    }

    /// <summary>
    /// Rewrites a lambda over the projected value as an expression over the document, so that
    /// <c>Select(d => new { d.Year }).Where(x => x.Year > 2000)</c> becomes <c>d.Year > 2000</c>.
    /// </summary>
    internal Expression OverDocument(LambdaExpression lambda)
    {
        Expression? projected = null;
        foreach (var projection in Projections)
            projected = Inline(projection, projected);
        return Inline(lambda, projected);
    }

    private static Expression Inline(LambdaExpression lambda, Expression? argument)
        => argument is null ? lambda.Body : new Inliner(lambda.Parameters[0], argument).Visit(lambda.Body);

    private static void RequireOneParameter(LambdaExpression lambda, string method)
    {
        if (lambda.Parameters.Count != 1)
            throw new NotSupportedException(
                $"'{method}' with an element position is not supported in a LeanCorpus LINQ query.");
    }

    /// <summary>Replaces a parameter, and reads members straight from the object that is being created.</summary>
    private sealed class Inliner(ParameterExpression parameter, Expression argument) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node)
            => node == parameter ? argument : node;

        protected override Expression VisitMember(MemberExpression node)
        {
            var receiver = Visit(node.Expression);
            switch (receiver)
            {
                case NewExpression { Members: { } members } created:
                    int index = members.IndexOf(node.Member);
                    if (index >= 0)
                        return created.Arguments[index];
                    break;
                case MemberInitExpression initialised:
                    foreach (var binding in initialised.Bindings)
                    {
                        if (binding is MemberAssignment assignment && assignment.Member == node.Member)
                            return assignment.Expression;
                    }
                    break;
            }

            return node.Update(receiver);
        }
    }
}
