using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Splits the expression for a result into values that the database returns and objects that are created from them.
/// </summary>
internal sealed class QueryProjection
{
    private static readonly Func<string, object> _missing = path => throw new InvalidOperationException(
        string.Format(CultureInfo.CurrentCulture, ErrorMessages.SelectedValueMissing, path));

    public QueryProjection(QueryPart part)
    {
        Part = part;
    }

    public QueryPart Part { get; }

    /// <summary>
    /// Gets the parameter for the values of a row.
    /// </summary>
    public ParameterExpression Values { get; } = Expression.Parameter(typeof(object?[]), "values");

    /// <summary>
    /// Finds out whether a translated expression only returns a value of the row that can be null.
    /// </summary>
    /// <param name="expression">The translated expression.</param>
    /// <returns>Whether nothing has to be evaluated.</returns>
    public bool IsValue(Expression expression) => expression is UnaryExpression { Operand: BinaryExpression { NodeType: ExpressionType.ArrayIndex } item }
        && item.Left == Values;

    public Expression Translate(Expression expression)
    {
        switch (expression)
        {
            // Each result gets objects of its own, also when they do not depend on the entity.
            case NewExpression creation:
                return creation.Update(creation.Arguments.Select(Translate));

            case MemberInitExpression creation:
                return creation.Update((NewExpression)Translate(creation.NewExpression), creation.Bindings.Select(binding => binding is MemberAssignment assignment
                    ? assignment.Update(Translate(assignment.Expression)) : throw QueryTranslator.NotSupported(expression)));

            case ListInitExpression list:
                return list.Update((NewExpression)Translate(list.NewExpression), list.Initializers.Select(item => item.Update(item.Arguments.Select(Translate))));

            case NewArrayExpression { NodeType: ExpressionType.NewArrayInit } array:
                return array.Update(array.Expressions.Select(Translate));

            case var _ when Part.Items.TryEvaluate(expression, out object? known):
                return Expression.Constant(known, expression.Type);

            // A choice can be between objects, which no database has.
            case ConditionalExpression choice:
                Expression test = Translate(choice.Test);
                return test is ConstantExpression { Value: bool isTrue } ? Translate(isTrue ? choice.IfTrue : choice.IfFalse)
                    : choice.Update(test, Translate(choice.IfTrue), Translate(choice.IfFalse));

            case BinaryExpression { NodeType: ExpressionType.Coalesce } choice:
                return choice.Update(Translate(choice.Left), choice.Conversion, Translate(choice.Right));

            // Such as the generated conversion of an entity to its model.
            case UnaryExpression { NodeType: ExpressionType.Convert } conversion when IsObject(conversion.Operand):
                return conversion.Update(Translate(conversion.Operand));

            // C# can write every value as a text, and in any format.
            case BinaryExpression { NodeType: ExpressionType.Add } text when text.Type == typeof(string):
                return text.Update(Translate(text.Left), text.Conversion, Translate(text.Right));

            case MethodCallExpression { Method.Name: "Concat" or "Format" } text when text.Method.DeclaringType == typeof(string):
                return text.Update(null, text.Arguments.Select(Translate));

            case MethodCallExpression { Method.Name: "ToString", Object: { Type.IsValueType: true } owner } text:
                return text.Update(Translate(owner), text.Arguments.Select(Translate));
        }

        QueryNode node = Part.Items.Translate(expression);
        bool isRequired = expression.Type.IsValueType && Nullable.GetUnderlyingType(expression.Type) is null;
        if (node is ConstantNode constant)
        {
            return constant.Value is null && isRequired ? Expression.Convert(GetMissing(expression), expression.Type)
                : Expression.Constant(constant.Value, expression.Type);
        }

        Expression value = Expression.ArrayIndex(Values, Expression.Constant(Part.Values.Count));
        Part.Values.Add(GetReader(node, expression));
        return Expression.Convert(isRequired ? Expression.Coalesce(value, GetMissing(expression)) : value, expression.Type);
    }

    private static MethodCallExpression GetMissing(Expression expression)
        => Expression.Call(Expression.Constant(_missing.Target), _missing.Method, Expression.Constant(expression.ToString()));

    private bool IsObject(Expression expression) => expression switch
    {
        NewExpression or MemberInitExpression or NewArrayExpression or ConditionalExpression => true,
        BinaryExpression { NodeType: ExpressionType.Coalesce } => true,
        UnaryExpression { NodeType: ExpressionType.Convert } conversion => IsObject(conversion.Operand),
        ParameterExpression or MemberExpression => !Part.Items.TryEvaluate(expression, out _)
            && Part.Items.Translate(expression) is EntityNode or ValueObjectNode,
        _ => false
    };

    private Func<QueryRow, UnitOfWork, object?> GetReader(QueryNode node, Expression expression)
    {
        switch (node)
        {
            case EntityNode { Source: var source }:
                return Part.AddEntity(source, expression == Part.Item);

            case ValueObjectNode { Source: var source, Path: var path }:
                Func<object?, object?> create = source.Map.Accessor.Members.First(member => member.Path == path).FromStored!;
                (int Column, StoredType Type)[] columns = [.. source.Map.GetValues(path)
                    .Select(slot => (Part.Select.AddColumn(source.GetValue(slot).Text), source.Map.Slots[slot].Mapping.Stored))];
                return (row, _) =>
                {
                    object?[] values = [.. columns.Select(column => row.Read(column.Column, column.Type, path))];
                    return values.All(value => value is null) ? null : create(values);
                };

            case CollectionNode:
                throw new NotSupportedException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.CollectionSelected, expression));

            default:
                ValueNode value = Part.Items.ToValue(node, null, expression).Match(other: null);
                int index = Part.Select.AddColumn(value.Text);
                ValueMapping mapping = value.Mapping;
                string text = expression.ToString();
                return (row, _) => row.Read(index, mapping.Stored, text) is { } stored
                    ? mapping.FromStored is null ? stored : mapping.FromStored(stored) : null;
        }
    }
}
