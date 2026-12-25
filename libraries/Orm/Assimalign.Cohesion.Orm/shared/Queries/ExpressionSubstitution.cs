using System;
using System.Linq;
using System.Linq.Expressions;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Puts an expression in the place of a lambda's parameter. A property of an object that the expression creates becomes
/// the value it is created with, so that a query can go on with the results of <c>Select</c>.
/// </summary>
internal sealed class ExpressionSubstitution : ExpressionVisitor
{
    private ExpressionSubstitution(ParameterExpression parameter, Expression argument)
    {
        Parameter = parameter;
        Argument = argument;
    }

    public ParameterExpression Parameter { get; }

    public Expression Argument { get; }

    public static Expression Apply(LambdaExpression lambda, Expression argument)
        => new ExpressionSubstitution(lambda.Parameters[0], argument).Visit(lambda.Body);

    protected override Expression VisitParameter(ParameterExpression node) => node == Parameter ? Argument : node;

    protected override Expression VisitMember(MemberExpression node)
    {
        Expression? owner = Visit(node.Expression);
        Expression? value = owner switch
        {
            // Only an anonymous type tells which argument a property has.
            NewExpression { Members: { } members } creation => creation.Arguments.Where((_, i) => members[i].Name == node.Member.Name).FirstOrDefault(),
            MemberInitExpression creation => creation.Bindings.OfType<MemberAssignment>()
                .FirstOrDefault(binding => binding.Member.Name == node.Member.Name)?.Expression,
            _ => null
        };
        return value ?? node.Update(owner);
    }
}
