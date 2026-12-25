using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;

// Deviates from the repo RootNamespace rule per design decision: this stateless helper is linked into the Orm packages
// whose verbs take a property selector, so that all of them read one the same way.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Reads which property a lambda selects.
/// </summary>
internal static class PropertySelector
{
    /// <summary>
    /// Gets the path from the lambda's parameter to the selected property, such as <c>Info.GivenName</c> for
    /// <c>user => user.Info!.GivenName</c>.
    /// </summary>
    /// <param name="selector">The expression to inspect.</param>
    /// <returns>The path, or <see langword="null"/> when the lambda selects anything other than a property of its parameter.</returns>
    public static string? GetPath(LambdaExpression selector) => GetPath(selector.Body, selector.Parameters[0]);

    /// <summary>
    /// Gets the path from a parameter to the property that an expression selects.
    /// </summary>
    /// <param name="expression">The expression to inspect.</param>
    /// <param name="parameter">The parameter that the path starts from.</param>
    /// <returns>The path, or <see langword="null"/> when the expression is anything other than a property of the parameter.</returns>
    public static string? GetPath(Expression? expression, ParameterExpression parameter)
    {
        Stack<string> path = new();
        while (expression != parameter)
        {
            switch (expression)
            {
                // The compiler converts the selected value when the lambda returns object.
                case UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } conversion:
                    expression = conversion.Operand;
                    break;

                case MemberExpression { Member: PropertyInfo property } member:
                    // Nullable<T>.Value is how C# reaches into an optional struct. It is not a step of the path.
                    if (property.Name != nameof(Nullable<int>.Value) || property.DeclaringType is null || Nullable.GetUnderlyingType(property.DeclaringType) is null)
                    {
                        path.Push(property.Name);
                    }

                    expression = member.Expression;
                    break;

                default:
                    return null;
            }
        }

        return path.Count > 0 ? string.Join('.', path) : null;
    }

    /// <summary>
    /// Gets the name of the property that the lambda selects directly on its parameter.
    /// </summary>
    /// <param name="selector">The expression to inspect.</param>
    /// <returns>The name, or <see langword="null"/> when the lambda selects anything else.</returns>
    public static string? GetName(LambdaExpression selector)
        => GetPath(selector) is { } path && !path.Contains('.') ? path : null;
}
