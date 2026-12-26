using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Turns C# expressions into the conditions and values of one query. Each database adds its words for them.
/// </summary>
internal sealed partial class QueryTranslator
{
    public QueryTranslator(QuerySelect select)
    {
        Select = select;
    }

    public QuerySelect Select { get; }

    /// <summary>
    /// Gets the entities that an expression can use. Each knows how to find the same entity in another query.
    /// </summary>
    public List<(ParameterExpression Item, EntitySource Source, Func<QueryTranslator, EntitySource> Copy)> Rows { get; } = [];

    public static NotSupportedException NotSupported(Expression expression) => new(string.Format(CultureInfo.CurrentCulture,
        expression is NewExpression or MemberInitExpression ? ErrorMessages.SelectedObjectUsed : ErrorMessages.ExpressionNotSupported, expression));

    /// <summary>
    /// Evaluates an expression that uses no entity, such as a variable.
    /// </summary>
    /// <param name="expression">The expression.</param>
    /// <returns>Its value.</returns>
    public static object? Evaluate(Expression expression) => expression switch
    {
        ConstantExpression constant => constant.Value,
        // A variable is a field of a class that the compiler creates.
        MemberExpression { Member: FieldInfo field, Expression: { } owner } when Evaluate(owner) is { } target => field.GetValue(target),
        _ => Expression.Lambda<Func<object?>>(Expression.Convert(SpanSubstitution.Apply(expression), typeof(object))).Compile(preferInterpretation: true)()
    };

    /// <summary>
    /// Evaluates an expression unless it uses an entity.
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
    /// Filters the rows. The conditions on lists come last, because then the database needs their items only for the rows that
    /// the others keep.
    /// </summary>
    /// <param name="conditions">The conditions.</param>
    public void AddConditions(IEnumerable<Expression> conditions)
    {
        ILookup<bool, Expression> parts = conditions.SelectMany(Split).ToLookup(UsesList);
        bool canHaveRows = parts[false].All(AddCondition);
        Select.KeepRows();
        _ = canHaveRows && parts[true].All(AddCondition);
    }

    private static IEnumerable<Expression> Split(Expression condition)
        => condition is BinaryExpression { NodeType: ExpressionType.AndAlso } both ? Split(both.Left).Concat(Split(both.Right)) : [condition];

    /// <summary>
    /// Filters the rows.
    /// </summary>
    /// <param name="condition">The condition.</param>
    /// <returns><see langword="false"/> when no row can satisfy it.</returns>
    private bool AddCondition(Expression condition)
    {
        switch (Translate(condition))
        {
            case ConstantNode { Value: bool isTrue }:
                if (!isTrue)
                {
                    Select.Conditions.Add("FALSE");
                }

                return isTrue;

            case ValueNode value:
                AddCondition(value);
                return true;

            default:
                throw NotSupported(condition);
        }
    }

    /// <summary>
    /// Finds the entity of the query by its key.
    /// </summary>
    /// <param name="key">The stored key.</param>
    public void AddKey(EntityKey key) => Array.ForEach(CompareKeys(Rows[0].Source, key), AddCondition);

    /// <summary>
    /// Translates an expression whose value is known only by the database.
    /// </summary>
    /// <param name="expression">The expression.</param>
    /// <param name="mapping">The conversion for a constant, or <see langword="null"/> when its type decides.</param>
    /// <returns>The value.</returns>
    public ValueNode TranslateValue(Expression expression, ValueMapping? mapping = null) => ToValue(Translate(expression), mapping, expression);

    /// <summary>
    /// Translates a value to order by.
    /// </summary>
    /// <param name="expression">The expression.</param>
    /// <returns>The value.</returns>
    /// <exception cref="NotSupportedException">C# would order it by something else than what is stored.</exception>
    public ValueNode TranslateOrder(Expression expression) => EnsureOrdered(TranslateValue(expression), expression);

    public QueryNode Translate(Expression expression)
    {
        if (TryEvaluate(expression, out object? value))
        {
            return new ConstantNode(value, expression.Type);
        }

        return expression switch
        {
            ParameterExpression item => new EntityNode(Rows.First(row => row.Item == item).Source),
            MemberExpression member => TranslateMember(member),
            MethodCallExpression call => TranslateCall(call),
            UnaryExpression unary => TranslateUnary(unary),
            BinaryExpression binary => TranslateBinary(binary),
            ConditionalExpression choice => TranslateChoice(choice),
            _ => throw NotSupported(expression)
        };
    }

    private void AddCondition(ValueNode condition)
    {
        if (condition.Search is not { } search || !Select.TryStartFrom(search.List, search.Value))
        {
            Select.Conditions.Add(condition.Term);
        }
    }

    private bool UsesRow(Expression expression) => ExpressionFinder.Contains(expression, part => Rows.Any(row => row.Item == part));

    private bool UsesList(Expression expression) => ExpressionFinder.Contains(expression,
        part => part.Type != typeof(string) && part.Type.IsAssignableTo(typeof(IEnumerable)) && UsesRow(part));

    /// <summary>
    /// Gets how the database writes an operator or a member of C#.
    /// </summary>
    /// <param name="name">The name of the member, or what the operator does.</param>
    /// <param name="count">The number of operands.</param>
    /// <returns>
    /// The text with <c>{0}</c> for the first operand and so on, or <see langword="null"/> when the database has none. A
    /// value that ends with an operation is in parentheses.
    /// </returns>
    private static partial string? GetFormat(string name, int count);

    private static string? Format(string name, params string[] operands) => (name switch
    {
        // Without one of the values there is no result, but a function such as GREATEST returns the other one.
        "Max" => "CASE WHEN {0} >= {1} THEN {0} WHEN {0} < {1} THEN {1} END",
        "Min" => "CASE WHEN {0} <= {1} THEN {0} WHEN {0} > {1} THEN {1} END",
        _ => GetFormat(name, operands.Length)
    }) is { } format ? string.Format(null, format, [.. operands]) : null;

    private static ValueNode Condition(string text, bool canBeNull)
        => new(text, ValueMapping.Boolean) { CanBeNull = canBeNull, IsCondition = true, IsOperation = true };

    /// <summary>
    /// Makes a value of what an expression was translated to, and a parameter of a constant.
    /// </summary>
    /// <param name="node">The translated expression.</param>
    /// <param name="mapping">The conversion for a constant, or <see langword="null"/> when its type decides.</param>
    /// <param name="expression">The expression.</param>
    /// <returns>The value.</returns>
    public ValueNode ToValue(QueryNode node, ValueMapping? mapping, Expression expression)
    {
        switch (node)
        {
            case ValueNode { IsCondition: true, CanBeNull: true } condition:
                return Condition(Format("IsTrue", condition.Operand)!, canBeNull: false);

            case ValueNode value:
                return value;

            case ConstantNode constant when (mapping ?? ValueMapping.Find(constant.Type)) is { } found:
                if (constant.Value is not null && !found.Type.IsInstanceOfType(constant.Value))
                {
                    break;
                }

                return found.ToSent(constant.Value) is { } sent
                    ? new ValueNode(Select.Statement.AddParameter(sent), found) : new ValueNode("NULL", found) { CanBeNull = true };
        }

        throw NotSupported(expression);
    }

    private QueryNode TranslateMember(MemberExpression member)
    {
        string name = member.Member.Name;
        QueryNode owner = Translate(member.Expression ?? throw NotSupported(member));
        if (Nullable.GetUnderlyingType(member.Member.DeclaringType!) is not null)
        {
            return name == nameof(Nullable<int>.Value) ? owner : IsNull(owner, isNull: false, member);
        }

        return owner switch
        {
            EntityNode { Source: var source } => GetMember(source, name, member),
            ValueObjectNode part => GetMember(part.Source, $"{part.Path}.{name}", member),
            CollectionNode collection when name == "Count" => Aggregate(collection, name, null, member),
            ConstantNode known => Continue(known, member, member.Expression, member.Update),
            ValueNode value => TranslateProperty(value, name, member),
            _ => throw NotSupported(member)
        };
    }

    private static QueryNode GetMember(EntitySource source, string path, MemberExpression member)
    {
        EntityMap map = source.Map;
        if (map.FindValue(path) is { } slot)
        {
            return source.GetValue(slot);
        }

        if (map.FindLink(path) is { } link)
        {
            return link.IsCollection ? new CollectionNode(member.Expression!, source, link) : new EntityNode(source.GetReference(link));
        }

        return map.GetValues(path).Any() ? new ValueObjectNode(source, path) : throw NotSupported(member);
    }

    // The model can decide a choice, such as one that asks for a required reference. Then C# evaluates the rest as well.
    private static ConstantNode Continue(ConstantNode known, Expression whole, Expression operand, Func<Expression, Expression> update)
        => new(known.Value is { } value ? Evaluate(update(Expression.Constant(value, operand.Type))) : null, whole.Type);

    private QueryNode TranslateUnary(UnaryExpression unary)
    {
        switch (unary.NodeType)
        {
            case ExpressionType.Not when (Nullable.GetUnderlyingType(unary.Type) ?? unary.Type) == typeof(bool):
                return Not(Translate(unary.Operand), unary);

            case ExpressionType.Negate or ExpressionType.NegateChecked:
                ValueNode number = TranslateNumber(unary.Operand);
                return new ValueNode($"-{number.Operand}", number.Mapping) { CanBeNull = number.CanBeNull, IsOperation = true };

            case ExpressionType.Convert or ExpressionType.ConvertChecked:
                return ConvertTo(Translate(unary.Operand), unary);

            case ExpressionType.ArrayLength:
                return TranslateProperty(TranslateValue(unary.Operand), nameof(Array.Length), unary);

            default:
                throw NotSupported(unary);
        }
    }

    private static QueryNode ConvertTo(QueryNode node, UnaryExpression conversion)
    {
        if (node is ConstantNode known)
        {
            return Continue(known, conversion, conversion.Operand, conversion.Update);
        }

        Type type = Nullable.GetUnderlyingType(conversion.Type) ?? conversion.Type;
        if (node is not ValueNode value)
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
                return Call(type == typeof(decimal) ? "ToDecimal" : type == typeof(double) ? "ToDouble" : "ToSingle", conversion, found, value);
            }
        }

        throw NotSupported(conversion);
    }

    // The type codes go up from SByte with the range, and those of the unsigned types are even.
    private static bool IsWider(Type type, Type other)
        => Type.GetTypeCode(type) >= Type.GetTypeCode(other) && ((int)Type.GetTypeCode(type) % 2 != 0 || (int)Type.GetTypeCode(other) % 2 == 0);

    private static QueryNode Not(QueryNode node, Expression expression) => node switch
    {
        ConstantNode { Value: bool value } => new ConstantNode(!value, typeof(bool)),
        ValueNode { IsCondition: true, CanBeNull: true } value => Condition(Format("IsNotTrue", value.Operand)!, canBeNull: false),
        ValueNode value => new ValueNode($"NOT {value.Operand}", ValueMapping.Boolean)
        {
            CanBeNull = value.CanBeNull,
            IsCondition = value.IsCondition,
            IsOperation = true
        },
        _ => throw NotSupported(expression)
    };

    private QueryNode TranslateBinary(BinaryExpression binary)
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
                QueryNode first = Translate(binary.Left);
                if (first is ConstantNode known)
                {
                    return known.Value is null ? Translate(binary.Right) : known;
                }

                ValueNode left = ToValue(first, null, binary);
                ValueNode right = TranslateValue(binary.Right, left.Mapping);
                EnsureSameForm(left, right, binary);
                return left.CanBeNull ? Coalesce(left, right) : left;

            case ExpressionType.And or ExpressionType.Or:
                return TranslateBits(binary.NodeType.ToString(), binary.Left, binary.Right, binary) with { IsOperation = true };

            default:
                ValueMapping? result = ValueMapping.Find(binary.Type);
                string format = binary.NodeType switch
                {
                    ExpressionType.Add or ExpressionType.AddChecked => "{0} + {1}",
                    ExpressionType.Subtract or ExpressionType.SubtractChecked => "{0} - {1}",
                    ExpressionType.Multiply or ExpressionType.MultiplyChecked => "{0} * {1}",
                    ExpressionType.Modulo => "{0} % {1}",
                    ExpressionType.Divide => GetFormat(result is { Stored.IsInteger: true } ? "DivideWhole" : "Divide", 2),
                    _ => null
                } ?? throw NotSupported(binary);
                ValueNode a = TranslateNumber(binary.Left);
                ValueNode b = TranslateNumber(binary.Right);
                return new ValueNode(string.Format(null, format, a.Operand, b.Operand), result!)
                {
                    CanBeNull = a.CanBeNull || b.CanBeNull,
                    IsOperation = true
                };
        }
    }

    private QueryNode TranslateChoice(ConditionalExpression choice)
    {
        QueryNode test = Translate(choice.Test);
        if (test is ConstantNode { Value: bool isTrue })
        {
            return Translate(isTrue ? choice.IfTrue : choice.IfFalse);
        }

        QueryNode first = Translate(choice.IfTrue);
        QueryNode second = Translate(choice.IfFalse);
        if (first is ConstantNode { Value: null } && second is ConstantNode { Value: null })
        {
            return first;
        }

        ValueMapping? mapping = (first as ValueNode ?? second as ValueNode)?.Mapping;
        ValueNode a = ToValue(first, mapping, choice.IfTrue);
        ValueNode b = ToValue(second, mapping, choice.IfFalse);
        EnsureSameForm(a, b, choice);
        return new ValueNode($"CASE WHEN {((ValueNode)test).Text} THEN {a.Text} ELSE {b.Text} END", a.Mapping) { CanBeNull = a.CanBeNull || b.CanBeNull };
    }

    private ValueNode TranslateNumber(Expression expression)
    {
        ValueNode value = TranslateValue(expression);
        return value.Mapping is { ToStored: null, Stored.IsNumber: true } ? value : throw NotSupported(expression);
    }

    // Only SQL has operators for bits. A ulong is a decimal there, and they do not widen the smallest integer as all others do.
    private ValueNode TranslateBits(string name, Expression left, Expression right, Expression whole)
    {
        ValueNode a = TranslateValue(left);
        ValueNode b = TranslateValue(right, a.Mapping);
        return Call(name, whole, a.Mapping, Widen(a, left), Widen(b, right));

        ValueNode Widen(ValueNode number, Expression expression)
            => number.Mapping is not { ToStored: null, Stored.IsInteger: true } || HasCode(number.Mapping.Type, TypeCode.UInt64) ? throw NotSupported(whole)
                : ExpressionFinder.Contains(expression, part => HasCode(part.Type, TypeCode.SByte)) ? Call("Widen", whole, number.Mapping, number) : number;

        static bool HasCode(Type type, TypeCode code) => Type.GetTypeCode(Nullable.GetUnderlyingType(type) ?? type) == code;
    }

    // C# leaves out the right side when the left one decides, and a variable there may be null then.
    private QueryNode Combine(BinaryExpression binary, bool isAnd)
    {
        QueryNode left = Translate(binary.Left);
        if (left is ConstantNode { Value: bool first })
        {
            return first == isAnd ? Translate(binary.Right) : left;
        }

        QueryNode right = Translate(binary.Right);
        if (right is ConstantNode { Value: bool second })
        {
            return second == isAnd ? left : right;
        }

        ValueNode a = ToOperand(left, binary.Left);
        ValueNode b = ToOperand(right, binary.Right);
        return Condition($"{a.Term} {(isAnd ? "AND" : "OR")} {b.Term}", a.CanBeNull || b.CanBeNull) with
        {
            IsCondition = binary.Type == typeof(bool),
            IsCombination = true
        };

        ValueNode ToOperand(QueryNode node, Expression side) => node as ValueNode ?? ToValue(node, null, side);
    }

    private QueryNode Compare(ExpressionType type, Expression left, Expression right, Expression whole)
    {
        if (left is MethodCallExpression { Method.Name: "CompareTo" or "Compare" } call && TryEvaluate(right, out object? zero) && zero is 0)
        {
            Expression[] sides = GetOperands(call, out bool ignoresCase);
            return sides.Length == 2 && !ignoresCase ? Compare(type, sides[0], sides[1], whole) : throw NotSupported(whole);
        }

        QueryNode first = Translate(left);
        QueryNode second = Translate(right);
        if (first is ConstantNode)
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
        if (isEquality && second is ConstantNode { Value: null })
        {
            return IsNull(first, type == ExpressionType.Equal, whole);
        }

        if (isEquality && first is EntityNode { Source: var entity })
        {
            ValueNode isSame = CompareKeys(entity, second, whole);
            return type == ExpressionType.Equal ? isSame : Not(isSame, whole);
        }

        ValueNode a = ToValue(first, null, whole);
        a = isEquality ? a.Match(second) : EnsureOrdered(a, whole);
        ValueNode b = ToValue(second, a.Mapping, whole);
        b = isEquality ? b.Match(a) : b;
        EnsureSameForm(a, b, whole);
        return Compare(type, a, b);
    }

    private static ValueNode Compare(ExpressionType type, ValueNode a, ValueNode b)
    {
        bool eitherNull = a.CanBeNull || b.CanBeNull;
        bool bothNull = a.CanBeNull && b.CanBeNull;
        // Only a comparison with = can use an index, and it finds the same entities unless both sides can be null.
        string? known = type == ExpressionType.Equal && bothNull ? "IsSame"
            : type == ExpressionType.NotEqual && eitherNull ? bothNull ? "IsNotSame" : "IsOther" : null;
        string sign = type switch
        {
            ExpressionType.Equal => "=",
            ExpressionType.NotEqual => "<>",
            ExpressionType.LessThan => "<",
            ExpressionType.LessThanOrEqual => "<=",
            ExpressionType.GreaterThan => ">",
            _ => ">="
        };
        ValueNode condition = Condition(known is null ? $"{a.Operand} {sign} {b.Operand}" : Format(known, a.Operand, b.Operand)!, eitherNull && known is null);
        return type == ExpressionType.Equal ? condition with { Search = FindSearch(a, b) } : condition;
    }

    private ValueNode CompareKeys(EntitySource source, QueryNode other, Expression whole)
    {
        ValueNode[] parts = other switch
        {
            EntityNode { Source: var second } when second.Map.Root == source.Map.Root => CompareKeys(source.Key, second.Key),
            ConstantNode { Value: { } entity } when source.Map.Root.Family.FirstOrDefault(map => map.Accessor.Type == entity.GetType()) is { } map
                => CompareKeys(source, map.GetKey(entity)),
            _ => throw NotSupported(whole)
        };
        return parts is [var only] ? only
            : Condition(string.Join(" AND ", parts.Select(part => part.Text)), parts.Any(part => part.CanBeNull)) with { IsCombination = true };
    }

    private ValueNode[] CompareKeys(EntitySource source, EntityKey key) => CompareKeys(source.Key, [.. source.Map.GetSentKey(key)
        .Zip(source.Key, (part, value) => new ValueNode(Select.Statement.AddParameter(part), value.Mapping))]);

    private static ValueNode[] CompareKeys(IReadOnlyList<ValueNode> left, IReadOnlyList<ValueNode> right)
        => [.. left.Zip(right, (a, b) => Compare(ExpressionType.Equal, a, b))];

    /// <summary>
    /// Finds out whether a query can start from the value that this one has to have.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <param name="wanted">What it has to be equal to.</param>
    /// <returns>The value and a list with the wanted one, or <see langword="null"/> when the condition itself is as good.</returns>
    private static partial (string Value, string List)? FindSearch(ValueNode value, ValueNode wanted);

    private static QueryNode IsNull(QueryNode node, bool isNull, Expression whole)
    {
        if (node is ConstantNode constant)
        {
            return new ConstantNode(constant.Value is null == isNull, typeof(bool));
        }

        string[] values = node switch
        {
            ValueNode { CanBeNull: false } or EntityNode { Source.IsOptional: false } or CollectionNode => [],
            ValueNode value => [value.Operand],
            EntityNode { Source: var source } => [source.Presence],
            ValueObjectNode part => [.. part.Source.Map.GetValues(part.Path).Select(slot => part.Source.GetValue(slot).Operand)],
            _ => throw NotSupported(whole)
        };
        return values.Length == 0 ? new ConstantNode(!isNull, typeof(bool))
            : Condition(string.Join(isNull ? " AND " : " OR ", values.Select(value => Format(isNull ? "IsNull" : "IsNotNull", value))), canBeNull: false)
                with { IsCombination = values.Length > 1 };
    }

    // C# compares enums and characters as numbers, and a database can have a text for them.
    private static void EnsureSameForm(ValueNode a, ValueNode b, Expression whole)
    {
        StoredType first = a.Mapping.Stored;
        StoredType second = b.Mapping.Stored;
        if (first.IsName != second.IsName || first.Element == typeof(char) != (second.Element == typeof(char)))
        {
            throw NotSupported(whole);
        }
    }

    private static ValueNode EnsureOrdered(ValueNode value, Expression whole) => !value.Mapping.Stored.IsName ? value
        : throw new NotSupportedException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.NameOrdered, whole));
}
