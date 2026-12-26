using System;
using System.Linq.Expressions;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Finds out whether an expression has a certain part.
/// </summary>
internal sealed class ExpressionFinder : ExpressionVisitor
{
    private ExpressionFinder(Func<Expression, bool> isWanted)
    {
        IsWanted = isWanted;
    }

    public Func<Expression, bool> IsWanted { get; }

    public bool IsFound { get; private set; }

    public static bool Contains(Expression expression, Func<Expression, bool> isWanted)
    {
        ExpressionFinder finder = new(isWanted);
        finder.Visit(expression);
        return finder.IsFound;
    }

    public override Expression? Visit(Expression? node)
    {
        IsFound = IsFound || node is not null && IsWanted(node);
        return IsFound ? node : base.Visit(node);
    }
}
