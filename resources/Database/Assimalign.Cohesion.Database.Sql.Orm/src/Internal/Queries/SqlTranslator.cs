using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;

using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

/// <summary>
/// Turns C# expressions into the conditions and values of one <c>SELECT</c>.
/// </summary>
internal sealed partial class SqlTranslator
{
    public SqlTranslator(SqlSelect select)
    {
        Select = select;
    }

    public SqlSelect Select { get; }

    /// <summary>
    /// Gets the entities that an expression can use. Each knows how to find the same entity in another <c>SELECT</c>.
    /// </summary>
    public List<(ParameterExpression Item, EntitySource Source, Func<SqlTranslator, EntitySource> Copy)> Rows { get; } = [];

    public static NotSupportedException NotSupported(Expression expression) => new(string.Format(CultureInfo.CurrentCulture,
        expression is NewExpression or MemberInitExpression ? ErrorMessages.SelectedObjectUsed : ErrorMessages.ExpressionNotSupported, expression));

    /// <summary>
    /// Evaluates an expression that uses no entity, such as a variable.
    /// </summary>
    /// <param name="expression">The expression.</param>
    /// <param name="value">Its value.</param>
    /// <returns>Whether the expression has a value before the query is sent.</returns>
    public bool TryEvaluate(Expression expression, out object? value)
    {
        bool isKnown = !UsesRow(expression);
        value = isKnown ? Evaluate(expression) : null;
        return isKnown;
    }

    /// <summary>
    /// Filters the rows.
    /// </summary>
    /// <param name="condition">The condition.</param>
    /// <returns><see langword="false"/> when no row can satisfy it.</returns>
    public bool AddCondition(Expression condition)
    {
        if (condition is BinaryExpression { NodeType: ExpressionType.AndAlso } both)
        {
            return AddCondition(both.Left) && AddCondition(both.Right);
        }

        switch (Translate(condition))
        {
            case SqlConstant { Value: bool isTrue }:
                if (!isTrue)
                {
                    Select.Conditions.Add("FALSE");
                }

                return isTrue;

            case SqlValue value:
                if (value.Search is not { } search || !Select.TryStartFrom(search.List, search.Column))
                {
                    Select.Conditions.Add(value.Term);
                }

                return true;

            default:
                throw NotSupported(condition);
        }
    }

    /// <summary>
    /// Translates an expression whose value is known only by the database.
    /// </summary>
    /// <param name="expression">The expression.</param>
    /// <param name="mapping">The conversion for a constant, or <see langword="null"/> when its type decides.</param>
    /// <returns>The value.</returns>
    public SqlValue TranslateValue(Expression expression, ValueMapping? mapping = null) => ToValue(Translate(expression), mapping, expression);

    public SqlNode Translate(Expression expression)
    {
        if (TryEvaluate(expression, out object? value))
        {
            return new SqlConstant(value, expression.Type);
        }

        return expression switch
        {
            ParameterExpression item => new SqlEntity(Rows.First(row => row.Item == item).Source),
            MemberExpression member => TranslateMember(member),
            MethodCallExpression call => TranslateCall(call),
            UnaryExpression unary => TranslateUnary(unary),
            BinaryExpression binary => TranslateBinary(binary),
            ConditionalExpression choice => TranslateChoice(choice),
            _ => throw NotSupported(expression)
        };
    }

    private bool UsesRow(Expression expression)
    {
        RowFinder finder = new(Rows.Select(row => row.Item));
        finder.Visit(expression);
        return finder.IsFound;
    }

    private static object? Evaluate(Expression expression) => expression switch
    {
        ConstantExpression constant => constant.Value,
        // A variable is a field of a class that the compiler creates.
        MemberExpression { Member: FieldInfo field, Expression: { } owner } when Evaluate(owner) is { } target => field.GetValue(target),
        _ => Expression.Lambda<Func<object?>>(Expression.Convert(expression, typeof(object))).Compile(preferInterpretation: true)()
    };

    private static SqlValue Condition(string text, bool canBeNull)
        => new(text, ValueMapping.Boolean) { CanBeNull = canBeNull, IsCondition = true, IsOperation = true };

    /// <summary>
    /// Makes a value of what an expression was translated to, and a parameter of a constant.
    /// </summary>
    /// <param name="node">The translated expression.</param>
    /// <param name="mapping">The conversion for a constant, or <see langword="null"/> when its type decides.</param>
    /// <param name="expression">The expression.</param>
    /// <returns>The value.</returns>
    public SqlValue ToValue(SqlNode node, ValueMapping? mapping, Expression expression)
    {
        switch (node)
        {
            case SqlValue { IsCondition: true, CanBeNull: true } condition:
                return Condition($"{condition.Operand} IS TRUE", canBeNull: false);

            case SqlValue value:
                return value;

            case SqlConstant constant when (mapping ?? ValueMapping.Find(constant.Type)) is { } found:
                if (constant.Value is not null && !found.Type.IsInstanceOfType(constant.Value))
                {
                    break;
                }

                return found.ToSent(constant.Value) is { } sent
                    ? new SqlValue(Select.Statement.AddParameter(sent), found) : new SqlValue("NULL", found) { CanBeNull = true };
        }

        throw NotSupported(expression);
    }

    private SqlNode TranslateMember(MemberExpression member)
    {
        string name = member.Member.Name;
        SqlNode owner = Translate(member.Expression ?? throw NotSupported(member));
        if (Nullable.GetUnderlyingType(member.Member.DeclaringType!) is not null)
        {
            return name == nameof(Nullable<int>.Value) ? owner : IsNull(owner, isNull: false, member);
        }

        return owner switch
        {
            SqlEntity { Source: var source } => GetMember(source, name, member),
            SqlValueObject part => GetMember(part.Source, $"{part.Path}.{name}", member),
            SqlCollection collection when name == "Count" => Aggregate(collection, name, null, member),
            SqlValue value => TranslateProperty(value, name, member),
            _ => throw NotSupported(member)
        };
    }

    private static SqlNode GetMember(EntitySource source, string path, MemberExpression member)
    {
        EntityMap map = source.Map;
        if (map.FindValue(path) is { } slot)
        {
            return source.GetValue(slot);
        }

        if (map.Links.FirstOrDefault(link => link.Index >= 0 && link.Navigation.Name == path) is { } link)
        {
            return link.IsCollection ? new SqlCollection(member.Expression!, source, link) : new SqlEntity(source.GetReference(link));
        }

        return map.GetValues(path).Any() ? new SqlValueObject(source, path) : throw NotSupported(member);
    }

    private SqlNode TranslateUnary(UnaryExpression unary)
    {
        switch (unary.NodeType)
        {
            case ExpressionType.Not when (Nullable.GetUnderlyingType(unary.Type) ?? unary.Type) == typeof(bool):
                return Not(Translate(unary.Operand), unary);

            case ExpressionType.Negate or ExpressionType.NegateChecked:
                SqlValue number = TranslateNumber(unary.Operand);
                return new SqlValue($"-{number.Operand}", number.Mapping) { CanBeNull = number.CanBeNull, IsOperation = true };

            case ExpressionType.Convert or ExpressionType.ConvertChecked:
                return ConvertTo(Translate(unary.Operand), unary);

            case ExpressionType.ArrayLength:
                return TranslateProperty(TranslateValue(unary.Operand), nameof(Array.Length), unary);

            default:
                throw NotSupported(unary);
        }
    }

    private static SqlNode ConvertTo(SqlNode node, UnaryExpression conversion)
    {
        Type type = Nullable.GetUnderlyingType(conversion.Type) ?? conversion.Type;
        if (node is not SqlValue value)
        {
            // An entity stays the same as one of its base classes or interfaces.
            return conversion.Method is null ? node : throw NotSupported(conversion);
        }

        ValueMapping mapping = value.Mapping;
        StoredType stored = mapping.Stored;
        if (type.IsAssignableFrom(mapping.Type))
        {
            return value;
        }

        if (conversion.Method is not null && type == stored.Type)
        {
            return value with { Mapping = mapping.Inner };
        }

        if (mapping.ToStored is null && ValueMapping.Find(type) is { Stored: var target } found)
        {
            // C# compares enums and characters as numbers.
            if (target.IsInteger && !type.IsEnum && (stored.Element.IsEnum || stored.Element == typeof(char)))
            {
                return value with { Mapping = mapping.AsNumber(type) };
            }

            if (stored.IsInteger && target.IsInteger && (type.IsEnum || IsWider(type, mapping.Type)))
            {
                return value with { Mapping = found };
            }

            if (target is { IsNumber: true, IsInteger: false } && (stored.IsInteger || stored.IsNumber && type == typeof(double)))
            {
                string name = type == typeof(decimal) ? "DECIMAL" : type == typeof(double) ? "DOUBLE PRECISION" : "REAL";
                return new SqlValue($"CAST({value.Text} AS {name})", found) { CanBeNull = value.CanBeNull };
            }
        }

        throw NotSupported(conversion);
    }

    // The type codes go up from SByte with the range, and those of the unsigned types are even.
    private static bool IsWider(Type type, Type other)
        => Type.GetTypeCode(type) >= Type.GetTypeCode(other) && ((int)Type.GetTypeCode(type) % 2 != 0 || (int)Type.GetTypeCode(other) % 2 == 0);

    private static SqlNode Not(SqlNode node, Expression expression) => node switch
    {
        SqlConstant { Value: bool value } => new SqlConstant(!value, typeof(bool)),
        SqlValue { IsCondition: true, CanBeNull: true } value => Condition($"{value.Operand} IS NOT TRUE", canBeNull: false),
        SqlValue value => new SqlValue($"NOT {value.Operand}", ValueMapping.Boolean)
        {
            CanBeNull = value.CanBeNull,
            IsCondition = value.IsCondition,
            IsOperation = true
        },
        _ => throw NotSupported(expression)
    };

    private SqlNode TranslateBinary(BinaryExpression binary)
    {
        bool isLogic = (Nullable.GetUnderlyingType(binary.Type) ?? binary.Type) == typeof(bool);
        switch (binary.NodeType)
        {
            case ExpressionType.AndAlso:
            case ExpressionType.And when isLogic:
                return Combine(binary, isAnd: true);

            case ExpressionType.OrElse:
            case ExpressionType.Or when isLogic:
                return Combine(binary, isAnd: false);

            case ExpressionType.Equal or ExpressionType.NotEqual or ExpressionType.LessThan or ExpressionType.LessThanOrEqual
                or ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual:
                return Compare(binary.NodeType, binary.Left, binary.Right, binary);

            case ExpressionType.Add when binary.Type == typeof(string):
                return Concat(binary);

            case ExpressionType.Coalesce when binary.Conversion is null:
                SqlNode first = Translate(binary.Left);
                if (first is SqlConstant known)
                {
                    return known.Value is null ? Translate(binary.Right) : known;
                }

                SqlValue left = ToValue(first, null, binary);
                SqlValue right = TranslateValue(binary.Right, left.Mapping);
                EnsureSameForm(left, right, binary);
                return left.CanBeNull ? new SqlValue($"COALESCE({left.Text}, {right.Text})", left.Mapping) { CanBeNull = right.CanBeNull } : left;

            default:
                string sign = binary.NodeType switch
                {
                    ExpressionType.Add or ExpressionType.AddChecked => "+",
                    ExpressionType.Subtract or ExpressionType.SubtractChecked => "-",
                    ExpressionType.Multiply or ExpressionType.MultiplyChecked => "*",
                    ExpressionType.Divide => "/",
                    ExpressionType.Modulo => "%",
                    ExpressionType.And when !isLogic => "&",
                    ExpressionType.Or when !isLogic => "|",
                    _ => throw NotSupported(binary)
                };
                SqlValue a = TranslateNumber(binary.Left);
                SqlValue b = TranslateNumber(binary.Right);
                return new SqlValue($"{a.Operand} {sign} {b.Operand}", ValueMapping.Find(binary.Type)!)
                {
                    CanBeNull = a.CanBeNull || b.CanBeNull,
                    IsOperation = true
                };
        }
    }

    private SqlNode TranslateChoice(ConditionalExpression choice)
    {
        SqlNode test = Translate(choice.Test);
        if (test is SqlConstant { Value: bool isTrue })
        {
            return Translate(isTrue ? choice.IfTrue : choice.IfFalse);
        }

        SqlNode first = Translate(choice.IfTrue);
        SqlNode second = Translate(choice.IfFalse);
        ValueMapping? mapping = (first as SqlValue ?? second as SqlValue)?.Mapping;
        SqlValue a = ToValue(first, mapping, choice.IfTrue);
        SqlValue b = ToValue(second, mapping, choice.IfFalse);
        EnsureSameForm(a, b, choice);
        return new SqlValue($"CASE WHEN {((SqlValue)test).Text} THEN {a.Text} ELSE {b.Text} END", a.Mapping) { CanBeNull = a.CanBeNull || b.CanBeNull };
    }

    private SqlValue TranslateNumber(Expression expression)
    {
        SqlValue value = TranslateValue(expression);
        return value.Mapping is { ToStored: null, Stored.IsNumber: true } ? value : throw NotSupported(expression);
    }

    // C# leaves out the right side when the left one decides, and a variable there may be null then.
    private SqlNode Combine(BinaryExpression binary, bool isAnd)
    {
        SqlNode left = Translate(binary.Left);
        if (left is SqlConstant { Value: bool first })
        {
            return first == isAnd ? Translate(binary.Right) : left;
        }

        SqlNode right = Translate(binary.Right);
        if (right is SqlConstant { Value: bool second })
        {
            return second == isAnd ? left : right;
        }

        SqlValue a = ToOperand(left, binary.Left);
        SqlValue b = ToOperand(right, binary.Right);
        return Condition($"{a.Term} {(isAnd ? "AND" : "OR")} {b.Term}", a.CanBeNull || b.CanBeNull) with
        {
            IsCondition = binary.Type == typeof(bool),
            IsCombination = true
        };

        SqlValue ToOperand(SqlNode node, Expression side) => node as SqlValue ?? ToValue(node, null, side);
    }

    private SqlNode Compare(ExpressionType type, Expression left, Expression right, Expression whole)
    {
        if (left is MethodCallExpression { Method.Name: "CompareTo" or "Compare" } call && TryEvaluate(right, out object? zero) && zero is 0)
        {
            Expression[] sides = GetOperands(call, out bool ignoresCase);
            return sides.Length == 2 && !ignoresCase ? Compare(type, sides[0], sides[1], whole) : throw NotSupported(whole);
        }

        SqlNode first = Translate(left);
        SqlNode second = Translate(right);
        if (first is SqlConstant)
        {
            (first, second) = (second, first);
            type = type switch
            {
                ExpressionType.LessThan => ExpressionType.GreaterThan,
                ExpressionType.LessThanOrEqual => ExpressionType.GreaterThanOrEqual,
                ExpressionType.GreaterThan => ExpressionType.LessThan,
                ExpressionType.GreaterThanOrEqual => ExpressionType.LessThanOrEqual,
                _ => type
            };
        }

        bool isEquality = type is ExpressionType.Equal or ExpressionType.NotEqual;
        if (isEquality && second is SqlConstant { Value: null })
        {
            return IsNull(first, type == ExpressionType.Equal, whole);
        }

        if (isEquality && first is SqlEntity { Source: var entity })
        {
            SqlValue isSame = CompareKeys(entity, second, whole);
            return type == ExpressionType.Equal ? isSame : Not(isSame, whole);
        }

        SqlValue a = ToValue(first, null, whole);
        SqlValue b = ToValue(second, a.Mapping, whole);
        EnsureSameForm(a, b, whole);
        if (!isEquality && a.Mapping.Stored.IsName)
        {
            throw new NotSupportedException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.EnumNameCompared, whole));
        }

        bool eitherNull = a.CanBeNull || b.CanBeNull;
        // Only a comparison with = can use an index, and it finds the same rows unless both sides can be null.
        string sign = type switch
        {
            ExpressionType.Equal => a.CanBeNull && b.CanBeNull ? "IS NOT DISTINCT FROM" : "=",
            ExpressionType.NotEqual => eitherNull ? "IS DISTINCT FROM" : "<>",
            ExpressionType.LessThan => "<",
            ExpressionType.LessThanOrEqual => "<=",
            ExpressionType.GreaterThan => ">",
            _ => ">="
        };
        return Condition($"{a.Operand} {sign} {b.Operand}", eitherNull && !sign.StartsWith("IS", StringComparison.Ordinal));
    }

    private SqlValue CompareKeys(EntitySource source, SqlNode other, Expression whole)
    {
        EntityMap map = source.Map;
        IEnumerable<string> values = other switch
        {
            SqlEntity { Source: var second } when second.Map == map => map.Key.Select(second.GetColumn),
            SqlConstant { Value: { } entity } when entity.GetType() == map.Accessor.Type => map.Key.Zip(map.GetKey(entity).Parts,
                (slot, part) => Select.Statement.AddParameter(map.Slots[slot].Mapping.Stored.ToSent(part))),
            _ => throw NotSupported(whole)
        };
        bool isOptional = other is SqlEntity { Source.IsOptional: true };
        string sign = source.IsOptional && isOptional ? "IS NOT DISTINCT FROM" : "=";
        return Condition(string.Join(" AND ", map.Key.Zip(values, (slot, value) => $"{source.GetColumn(slot)} {sign} {value}")),
            source.IsOptional != isOptional) with { IsCombination = map.Key.Count > 1 };
    }

    private static SqlNode IsNull(SqlNode node, bool isNull, Expression whole)
    {
        string[] columns = node switch
        {
            SqlValue { CanBeNull: false } or SqlEntity { Source.IsOptional: false } or SqlCollection => [],
            SqlValue value => [value.Operand],
            SqlEntity { Source: var source } => [source.GetColumn(source.Map.Key[0])],
            SqlValueObject part => [.. part.Source.Map.GetValues(part.Path).Select(part.Source.GetColumn)],
            _ => throw NotSupported(whole)
        };
        return columns.Length == 0 ? new SqlConstant(!isNull, typeof(bool))
            : Condition(string.Join(isNull ? " AND " : " OR ", columns.Select(column => $"{column} IS {(isNull ? "" : "NOT ")}NULL")), canBeNull: false)
                with { IsCombination = columns.Length > 1 };
    }

    private static void EnsureSameForm(SqlValue a, SqlValue b, Expression whole)
    {
        if (a.Mapping.Stored.IsName != b.Mapping.Stored.IsName)
        {
            throw NotSupported(whole);
        }
    }

    /// <summary>
    /// Finds out whether an expression uses an entity of the query.
    /// </summary>
    private sealed class RowFinder : ExpressionVisitor
    {
        public RowFinder(IEnumerable<ParameterExpression> rows)
        {
            Rows = rows;
        }

        public IEnumerable<ParameterExpression> Rows { get; }

        public bool IsFound { get; private set; }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            IsFound |= Rows.Contains(node);
            return node;
        }
    }
}
