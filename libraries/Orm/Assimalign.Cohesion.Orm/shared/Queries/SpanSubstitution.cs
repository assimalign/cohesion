using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Puts an array in the place of a span. C# passes an array to <c>Contains</c>, <c>SequenceEqual</c>, <c>Max</c> and
/// <c>Min</c> as a span, and an expression with one cannot be evaluated.
/// </summary>
internal sealed class SpanSubstitution : ExpressionVisitor
{
    private static readonly SpanSubstitution _instance = new();

    private static readonly Func<MethodCallExpression, object?, object?, object?, object?> _evaluate = Evaluate;

    public static Expression Apply(Expression expression) => _instance.Visit(expression);

    /// <summary>
    /// Gets the array that a span is made of.
    /// </summary>
    /// <param name="expression">The span, or any other expression.</param>
    /// <returns>The array, or the other expression itself.</returns>
    public static Expression GetArray(Expression expression) => expression switch
    {
        MethodCallExpression { Type.IsByRefLike: true, Arguments: [var array] } => array,
        UnaryExpression { Type.IsByRefLike: true, Operand: var array } => array,
        _ => expression
    };

    /// <summary>
    /// Gets the items of a list.
    /// </summary>
    /// <param name="list">The list. The span of an array that is <see langword="null"/> is empty.</param>
    /// <returns>The items.</returns>
    public static IEnumerable<object?> GetItems(object? list) => list is null ? [] : ((IEnumerable)list).Cast<object?>();

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        if (!node.Arguments.Any(argument => argument.Type.IsByRefLike))
        {
            return base.VisitMethodCall(node);
        }

        Expression none = Expression.Constant(null);
        Expression[] operands = [.. node.Arguments.Select(argument => Expression.Convert(Visit(GetArray(argument)), typeof(object))), none, none];
        return Expression.Convert(Expression.Call(_evaluate.Method, Expression.Constant(node, typeof(MethodCallExpression)), operands[0], operands[1], operands[2]), node.Type);
    }

    private static object? Evaluate(MethodCallExpression call, object? array, object? other, object? comparer)
    {
        IEnumerable<object?> items = GetItems(array);
        IEqualityComparer<object?>? equality = comparer is IEqualityComparer given ? EqualityComparer<object?>.Create((a, b) => given.Equals(a, b)) : null;
        bool isKnown = call.Method.DeclaringType == typeof(MemoryExtensions) && call.Method.IsGenericMethod && (comparer is null) == (equality is null);
        return isKnown ? call.Method.Name switch
        {
            "Contains" => items.Contains(other, equality),
            "SequenceEqual" => items.SequenceEqual(GetItems(other), equality),
            "Max" when other is null => items.Max() ?? GetNone(),
            "Min" when other is null => items.Min() ?? GetNone(),
            _ => throw QueryTranslator.NotSupported(call)
        } : throw QueryTranslator.NotSupported(call);

        // Only a type that allows null has a largest item of none. For any other one, C# throws as well.
        object? GetNone() => call.Type.IsValueType && Nullable.GetUnderlyingType(call.Type) is null ? items.First() : null;
    }
}
