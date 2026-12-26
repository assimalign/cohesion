using System;
using System.Linq;
using System.Linq.Expressions;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Puts an expression in the place of a lambda's parameter. A property of an object that the expression creates becomes
/// the value it is created with, so that a query can go on with the results of <c>Select</c>. A choice that a variable
/// decides becomes the part that C# takes. A known part can then be evaluated together with what is around it, and the
/// database does not have to be able to evaluate the other one.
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

    protected override Expression VisitConditional(ConditionalExpression node)
    {
        Expression test = Visit(node.Test);
        return TryEvaluate(test, out object? isTrue) ? Visit(isTrue is true ? node.IfTrue : node.IfFalse)
            : node.Update(test, Visit(node.IfTrue), Visit(node.IfFalse));
    }

    protected override Expression VisitBinary(BinaryExpression node)
    {
        bool isCoalesce = node.NodeType == ExpressionType.Coalesce;
        if (isCoalesce && GetValueType(node.Left) is var type && type != GetValueType(node))
        {
            // The right side has another type, as in number ?? 1.5m. Then C# converts the left one when it is not null.
            Expression value = Expression.Convert(node.Left, type);
            return Visit(Expression.Condition(Expression.Equal(node.Left, Expression.Constant(null, node.Left.Type)), node.Right,
                node.Conversion is null ? Expression.Convert(value, node.Type) : Apply(node.Conversion, value)));
        }

        bool isAnd = node.NodeType == ExpressionType.AndAlso;
        // Not the && and || that a type has of its own.
        bool isLogic = (isAnd || node.NodeType == ExpressionType.OrElse) && node.Type == typeof(bool);
        Expression left = Visit(node.Left);
        if ((isLogic || isCoalesce && node.Conversion is null) && TryEvaluate(left, out object? known))
        {
            // C# does not look at the right side when the left one decides.
            return (isCoalesce ? known is null : known is true == isAnd) ? Visit(node.Right) : Expression.Constant(known, node.Type);
        }

        Expression right = Visit(node.Right);
        return isLogic && TryEvaluate(right, out known) ? known is true == isAnd ? left : right
            : node.Update(left, node.Conversion, right);
    }

    // x.GetValueOrDefault(y) is another way to write x ?? y.
    protected override Expression VisitMethodCall(MethodCallExpression node)
        => node is { Method.Name: "GetValueOrDefault", Object: { } value, Arguments: [var otherwise] } && Nullable.GetUnderlyingType(value.Type) is not null
            ? Visit(Expression.Coalesce(value, otherwise)) : base.VisitMethodCall(node);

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

    private static Type GetValueType(Expression expression) => Nullable.GetUnderlyingType(expression.Type) ?? expression.Type;

    private static bool TryEvaluate(Expression expression, out object? value)
    {
        bool isKnown = !ExpressionFinder.Contains(expression, part => part is ParameterExpression);
        value = isKnown ? QueryTranslator.Evaluate(expression) : null;
        return isKnown;
    }
}
