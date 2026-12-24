using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;

using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

/// <summary>
/// Splits the expression for a result into values that the database returns and objects that are created from them.
/// </summary>
internal sealed class SqlProjection
{
    private static readonly Func<string, object> _missing = path => throw new InvalidOperationException(
        string.Format(CultureInfo.CurrentCulture, ErrorMessages.SelectedValueMissing, path));

    public SqlProjection(SqlQueryPart part)
    {
        Part = part;
    }

    public SqlQueryPart Part { get; }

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
                    ? assignment.Update(Translate(assignment.Expression)) : throw SqlTranslator.NotSupported(expression)));

            case ListInitExpression list:
                return list.Update((NewExpression)Translate(list.NewExpression), list.Initializers.Select(item => item.Update(item.Arguments.Select(Translate))));

            case NewArrayExpression { NodeType: ExpressionType.NewArrayInit } array:
                return array.Update(array.Expressions.Select(Translate));

            case var _ when Part.Items.TryEvaluate(expression, out object? known):
                return Expression.Constant(known, expression.Type);

            // A choice can be between objects, which SQL does not have.
            case ConditionalExpression choice:
                return choice.Update(Translate(choice.Test), Translate(choice.IfTrue), Translate(choice.IfFalse));

            case BinaryExpression { NodeType: ExpressionType.Coalesce } choice:
                return choice.Update(Translate(choice.Left), choice.Conversion, Translate(choice.Right));

            // Such as the generated conversion of an entity to its model.
            case UnaryExpression { NodeType: ExpressionType.Convert } conversion when IsObject(conversion.Operand):
                return conversion.Update(Translate(conversion.Operand));
        }

        SqlNode node = Part.Items.Translate(expression);
        if (node is SqlConstant constant)
        {
            return Expression.Constant(constant.Value, expression.Type);
        }

        Expression value = Expression.ArrayIndex(Values, Expression.Constant(Part.Values.Count));
        Part.Values.Add(GetReader(node, expression));
        if (expression.Type.IsValueType && Nullable.GetUnderlyingType(expression.Type) is null)
        {
            value = Expression.Coalesce(value, Expression.Call(Expression.Constant(_missing.Target), _missing.Method, Expression.Constant(expression.ToString())));
        }

        return Expression.Convert(value, expression.Type);
    }

    private bool IsObject(Expression expression) => expression switch
    {
        NewExpression or MemberInitExpression or NewArrayExpression or ConditionalExpression => true,
        BinaryExpression { NodeType: ExpressionType.Coalesce } => true,
        UnaryExpression { NodeType: ExpressionType.Convert } conversion => IsObject(conversion.Operand),
        ParameterExpression or MemberExpression => !Part.Items.TryEvaluate(expression, out _)
            && Part.Items.Translate(expression) is SqlEntity or SqlValueObject,
        _ => false
    };

    private Func<SqlRow, UnitOfWork, object?> GetReader(SqlNode node, Expression expression)
    {
        switch (node)
        {
            case SqlEntity { Source: var source }:
                return Part.AddEntity(source, expression == Part.Item);

            case SqlValueObject { Source: var source, Path: var path }:
                Func<object?, object?> create = source.Map.Accessor.Members.First(member => member.Path == path).FromStored!;
                (int Column, StoredType Type)[] columns = [.. source.Map.GetValues(path)
                    .Select(slot => (Part.Select.AddColumn(source.GetColumn(slot)), source.Map.Slots[slot].Mapping.Stored))];
                return (row, _) =>
                {
                    object?[] values = [.. columns.Select(column => Part.ReadValue(row, column.Column, column.Type, path))];
                    return values.All(value => value is null) ? null : create(values);
                };

            case SqlCollection:
                throw new NotSupportedException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.CollectionSelected, expression));

            default:
                SqlValue value = Part.Items.ToValue(node, null, expression);
                int index = Part.Select.AddColumn(value.Text);
                ValueMapping mapping = value.Mapping;
                string text = expression.ToString();
                return (row, _) => Part.ReadValue(row, index, mapping.Stored, text) is { } stored
                    ? mapping.FromStored is null ? stored : mapping.FromStored(stored) : null;
        }
    }
}
