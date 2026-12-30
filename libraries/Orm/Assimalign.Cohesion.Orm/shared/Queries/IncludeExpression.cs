using System;
using System.Linq;
using System.Linq.Expressions;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Is a call of <c>Include</c> or <c>ThenInclude</c> in the tree of a query, which LINQ has no method for.
/// </summary>
internal sealed class IncludeExpression : Expression
{
    public IncludeExpression(Expression source, QueryStep.Include step)
    {
        Source = source;
        Step = step;
    }

    public Expression Source { get; }

    public QueryStep.Include Step { get; }

    public override ExpressionType NodeType => ExpressionType.Extension;

    public override Type Type => Source.Type;

    public override string ToString() => $"{Source}.Include({string.Join('.', Step.Path.Select(link => link.Navigation.Name))})";

    protected override Expression VisitChildren(ExpressionVisitor visitor)
    {
        Expression source = visitor.Visit(Source);
        return source == Source ? this : new IncludeExpression(source, Step);
    }
}
