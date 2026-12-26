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

    /// <summary>
    /// Translates a value of a result.
    /// </summary>
    /// <param name="expression">The expression of the query.</param>
    /// <returns>The expression that creates the value from those of a row.</returns>
    public Expression Translate(Expression expression) => Translate(expression, expression.Type);

    // The type of the result is another one only when it allows null and that of the expression does not, or the other way
    // round. A value that is missing is null when the type of the result allows it.
    private Expression Translate(Expression expression, Type type)
    {
        Expression result = Create(expression, type);
        return result.Type == type ? result : Expression.Convert(result, type);
    }

    private Expression Create(Expression expression, Type type)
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
                return GetConstant(known, expression, type);

            // A choice can be between objects, which no database has.
            case ConditionalExpression choice:
                Expression test = Translate(choice.Test);
                return test is ConstantExpression { Value: bool isTrue } ? Translate(isTrue ? choice.IfTrue : choice.IfFalse, type)
                    : Expression.Condition(test, Translate(choice.IfTrue, type), Translate(choice.IfFalse, type));

            case BinaryExpression { NodeType: ExpressionType.Coalesce } choice:
                return Expression.Coalesce(Translate(choice.Left), Translate(choice.Right, type), choice.Conversion);

            // A database has only some of the conversions of C#.
            case UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } conversion:
                return ConvertTo(conversion, type);

            // The test of number ?? 1.5, which is a choice here, can have such a conversion as well. An entity as its base class has none.
            case BinaryExpression { NodeType: ExpressionType.Equal or ExpressionType.NotEqual, Left: UnaryExpression { NodeType: ExpressionType.Convert } converted, Right: ConstantExpression { Value: null } } comparison
                when converted.Method is not null || converted.Type.IsValueType:
                return Expression.MakeBinary(comparison.NodeType, Translate(converted, typeof(object)), Expression.Constant(null));

            // C# can write every value as a text, and in any format.
            case BinaryExpression { NodeType: ExpressionType.Add } text when text.Type == typeof(string):
                return text.Update(Translate(text.Left), text.Conversion, Translate(text.Right));

            case MethodCallExpression { Method.Name: "Concat" or "Format" } text when text.Method.DeclaringType == typeof(string):
                return text.Update(null, text.Arguments.Select(Translate));

            case MethodCallExpression { Method.Name: "ToString", Object: { Type.IsValueType: true } owner } text:
                return text.Update(Translate(owner), text.Arguments.Select(Translate));
        }

        QueryNode node = Part.Items.Translate(expression);
        if (node is ConstantNode constant)
        {
            return GetConstant(constant.Value, expression, type);
        }

        Expression value = Expression.ArrayIndex(Values, Expression.Constant(Part.Values.Count));
        Part.Values.Add(GetReader(node, expression));
        return Expression.Convert(IsRequired(type) ? Expression.Coalesce(value, GetMissing(expression)) : value, type);
    }

    private Expression ConvertTo(UnaryExpression conversion, Type type)
    {
        Expression operand = conversion.Operand;
        Type from = GetValueType(operand.Type);
        if (conversion.Type == typeof(object) || GetValueType(conversion.Type) == from)
        {
            return Translate(operand, type);
        }

        if (!from.IsValueType)
        {
            // C# also calls the conversion for null, and an interpreted one would leave the call out.
            return conversion.Method is null ? conversion.Update(Translate(operand)) : Expression.Call(conversion.Method, Translate(operand));
        }

        if (IsRequired(type))
        {
            return conversion.Update(Translate(operand, from));
        }

        ParameterExpression value = Expression.Variable(typeof(object));
        return Expression.Block([value], Expression.Assign(value, Translate(operand, typeof(object))), Expression.Condition(
            Expression.Equal(value, Expression.Constant(null)), Expression.Constant(null, type), Expression.Convert(conversion.Update(Expression.Convert(value, from)), type)));
    }

    private static Expression GetConstant(object? value, Expression expression, Type type)
        => value is null && IsRequired(type) ? Expression.Convert(GetMissing(expression), type) : Expression.Constant(value, type);

    private static MethodCallExpression GetMissing(Expression expression)
        => Expression.Call(Expression.Constant(_missing.Target), _missing.Method, Expression.Constant(expression.ToString()));

    private static bool IsRequired(Type type) => type.IsValueType && Nullable.GetUnderlyingType(type) is null;

    private static Type GetValueType(Type type) => Nullable.GetUnderlyingType(type) ?? type;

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
