using System;
using System.Globalization;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlExpressionEvaluator
{
    internal static SqlSearchValue SearchOutput(SqlBoundExpression? expression, SqlType? declared)
    {
        if (declared == SqlType.TsVector || expression is not null && IsVector(expression)) { return SqlSearchValue.Vector; }
        if (declared == SqlType.TsQuery || expression is not null && IsQuery(expression)) { return SqlSearchValue.Query; }
        return SqlSearchValue.None;
    }

    // A projected search value uses the text wire format. Restore its identity
    // before resolving operators or validating a collection element.
    private static SqlBoundExpression SearchInput(SqlSearchValue kind, SqlBoundExpression input) => kind switch
    {
        SqlSearchValue.Vector => new SqlBoundSpecialForm("TSVECTOR", [input], default),
        SqlSearchValue.Query => new SqlBoundSpecialForm("TSQUERY", [input], default),
        _ => input,
    };

    internal void RememberSearchKeys(SqlBoundKey[] keys)
    {
        foreach (var key in keys)
        {
            if (IsVector(key.Value) || IsQuery(key.Value))
            {
                (_typing ??= new SqlTypingMemory(null)).SearchKeys = keys;
                return;
            }
        }
    }

    private SqlBoundExpression BindValueSlot(SqlExpression syntax, int ordinal)
    {
        var slot = new SqlBoundSlot(ordinal);
        if (_projectionSources is not null && _projectionSources.TryGetValue(syntax, out var source))
        { return SearchInput(SearchOutput(source.Value, null), slot); }
        var keys = _typing?.SlotScope?._typing?.SearchKeys;
        return keys is not null && (uint)ordinal < (uint)keys.Length
            ? SearchInput(SearchOutput(keys[ordinal].Value, null), slot) : slot;
    }

    private static SqlBoundExpression SearchAlternative(SqlBoundExpression result, SqlBoundExpression[] alternatives)
    {
        foreach (var operand in alternatives)
        {
            var kind = SearchOutput(operand, null);
            if (kind != SqlSearchValue.None) { return SearchInput(kind, result); }
        }
        return result;
    }

    private static void CheckCollectionElement(SqlBoundExpression value)
    {
        if (IsQuery(value) || IsVector(value))
        { throw new SqlPlanningException("CS05100", ErrorMessages.TextExpressionOnly); }
    }

    private static bool IsSearchFunction(string name) => name is "TO_TSVECTOR" or "TO_TSQUERY" or "PLAINTO_TSQUERY"
        or "PHRASETO_TSQUERY" or "WEBSEARCH_TO_TSQUERY" or "TS_RANK" or "TS_RANK_CD";

    private static bool IsSearchForm(string name) => IsSearchFunction(name) ||
        name is "TSVECTOR" or "TSQUERY" or "@@" or "&&" or "||" or "!!" or "<->";

    private static bool IsQuery(SqlBoundExpression operand) => operand is SqlBoundSpecialForm
    {
        Name: "TSQUERY" or "TO_TSQUERY" or "PLAINTO_TSQUERY" or "PHRASETO_TSQUERY" or "WEBSEARCH_TO_TSQUERY"
            or "&&" or "||" or "!!" or "<->"
    };

    private static bool IsVector(SqlBoundExpression operand) => operand is SqlBoundSpecialForm { Name: "TSVECTOR" or "TO_TSVECTOR" };

    private SqlBoundExpression SearchLiteral(SqlExpression syntax, SqlBoundExpression value, bool query)
    {
        if (query ? IsQuery(value) : IsVector(value)) { return value; }
        if (syntax is SqlLiteralExpression { LiteralType: SqlLiteralType.String or SqlLiteralType.Null } ||
            syntax is SqlParameterExpression && StaticTypeOf(syntax) is DatabaseType.Null or DatabaseType.String or DatabaseType.Character)
        { return new SqlBoundSpecialForm(query ? "TSQUERY" : "TSVECTOR", [value], default); }
        throw new SqlPlanningException("CS01006", ErrorMessages.TextOperandInvalid, syntax.Location);
    }

    private SqlBoundSpecialForm BindSearchOperator(SqlBinaryExpression binary, SqlBoundExpression left, SqlBoundExpression right)
    {
        if (binary.Operator == SqlBinaryOperator.TextMatch)
        {
            // Put the vector first for both spellings so planning needs just one shape.
            if (IsQuery(left) || IsVector(right))
            {
                return new SqlBoundSpecialForm("@@", [SearchLiteral(binary.Right, right, false), SearchLiteral(binary.Left, left, true)], default);
            }
            if (!IsVector(left) && IsQuery(right) && (!_functions.Types.HasEnums || EnumType(binary.Left) is null) &&
                StaticTypeOf(binary.Left) is DatabaseType.Null or DatabaseType.Character or DatabaseType.String)
            { left = new SqlBoundSpecialForm("TO_TSVECTOR", [left], default); }
            return new SqlBoundSpecialForm("@@", [SearchLiteral(binary.Left, left, false), SearchLiteral(binary.Right, right, true)], default);
        }

        string op = binary.Operator switch
        {
            SqlBinaryOperator.ArrayOverlap => "&&",
            SqlBinaryOperator.QueryPhrase => "<->",
            _ => "||",
        };
        return new SqlBoundSpecialForm(op, [SearchLiteral(binary.Left, left, true), SearchLiteral(binary.Right, right, true)], default);
    }

    private SqlBoundSpecialForm BindSearchFunction(SqlFunctionCallExpression call, SqlBuiltinScalarFunction function,
        SqlBoundExpression[] arguments)
    {
        // Enum labels share TEXT storage. A typed NULL must fail resolution too.
        if (_functions.Types.HasEnums)
        {
            foreach (var argument in call.Arguments)
            {
                if (EnumType(argument) is not null)
                { throw new SqlPlanningException("CS01006", ErrorMessages.TextOperandInvalid, argument.Location); }
            }
        }

        if (function.Name is "TS_RANK" or "TS_RANK_CD")
        {
            int first = function.ParameterAt(0) == SqlType.RankWeights ? 1 : 0;
            arguments[first] = SearchLiteral(call.Arguments[first], arguments[first], false);
            arguments[first + 1] = SearchLiteral(call.Arguments[first + 1], arguments[first + 1], true);
        }
        else
        {
            if (IsQuery(arguments[^1]) || IsVector(arguments[^1]))
            { throw new SqlPlanningException("CS01006", ErrorMessages.TextOperandInvalid, call.Location); }
            if (arguments.Length == 2)
            {
                if (arguments[0] is not SqlBoundConstant constant)
                { throw new SqlPlanningException("CS05102", ErrorMessages.TextConfigConstant, call.Location); }
                if (constant.Value is string config) { SqlTextSearch.Analyzer(config); }
            }
        }
        return new SqlBoundSpecialForm(function.Name, arguments, default);
    }

    // Nested calls carry native values. Only delivery to another SQL expression
    // or a projection needs the canonical string.
    internal object? EvaluateSearch(SqlBoundSpecialForm form, object?[] row)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        try
        {
            SqlObjectBuffer buffer = default;
            Span<object?> args = buffer[..form.Arguments.Length];
            bool hasNull = false;
            for (int i = 0; i < args.Length; i++)
            {
                var operand = form.Arguments[i];
                args[i] = operand is SqlBoundSpecialForm nested && IsSearchForm(nested.Name)
                    ? EvaluateSearch(nested, row) : EvaluateCore(operand, row);
                hasNull |= args[i] is null;
            }
            if (hasNull) { return null; }

            switch (form.Name)
            {
                case "@@": return Box(((TextQuery)args[1]!).Matches((TextVector)args[0]!));
                case "!!":
                    var query = (TextQuery)args[0]!;
                    return query.Root.Kind == TextQueryKind.Empty ? query : TextQuery.Create(TextQueryNode.Create(TextQueryKind.Not, query.Root));
                case "&&" or "||" or "<->": return SqlTextSearch.Combine(form.Name, (TextQuery)args[0]!, (TextQuery)args[1]!);
                case "TS_RANK" or "TS_RANK_CD":
                    int first = args[0] is TextVector ? 0 : 1;
                    var weights = first == 0 ? null : args[0] as SqlArray ?? SqlArray.ConvertTo(args[0]!, SqlType.RankWeights.Storage, true);
                    int flags = args.Length == first + 2 ? 0 : Convert.ToInt32(args[^1], CultureInfo.InvariantCulture);
                    return SqlTextSearch.Rank(form.Name == "TS_RANK_CD", (TextVector)args[first]!, (TextQuery)args[first + 1]!, weights, flags);
                case "TSVECTOR" when args[0] is TextVector: return args[0];
                case "TSQUERY" when args[0] is TextQuery: return args[0];
            }

            string text = args[^1] switch
            {
                string input => input,
                SqlCharacter character => character.Text.TrimEnd(' '),
                _ => throw new SqlPlanningException("CS01006", ErrorMessages.TextOperandInvalid),
            };
            var analyzer = args.Length == 1 ? TextAnalyzer.English : SqlTextSearch.Analyzer((string)args[0]!);
            return SqlTextSearch.Construct(form.Name, analyzer, text);
        }
        catch (TextException error) { throw SqlTextSearch.Translate(error); }
    }
}
