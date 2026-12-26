using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Finds out whether an expression uses one of some parameters.
/// </summary>
internal sealed class ParameterFinder : ExpressionVisitor
{
    private ParameterFinder(IEnumerable<ParameterExpression> parameters)
    {
        Parameters = parameters;
    }

    public IEnumerable<ParameterExpression> Parameters { get; }

    public bool IsFound { get; private set; }

    public static bool IsUsed(Expression expression, IEnumerable<ParameterExpression> parameters)
    {
        ParameterFinder finder = new(parameters);
        finder.Visit(expression);
        return finder.IsFound;
    }

    protected override Expression VisitParameter(ParameterExpression node)
    {
        IsFound |= Parameters.Contains(node);
        return node;
    }
}
