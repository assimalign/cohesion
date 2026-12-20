using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// The SQL engine's built-in functions, and the rules every function name follows. The built-ins
/// are internal sealed leaves of the public function family, registered through the same
/// <see cref="SqlFunctionCollection.Add"/> an application calls, so the engine executes its own
/// functions exactly as it executes an application's (phase E2, owner decision 60 of 2026-10-09).
/// </summary>
/// <remarks>
/// <para>
/// T1 signatures reject incompatible inputs while planning, before reading any row (#1120).
/// </para>
/// <para>
/// The special forms (<c>COALESCE</c>, <c>GREATEST</c>, <c>LEAST</c>, <c>NULLIF</c>, <c>CASE</c>, <c>CAST</c>, <c>EXTRACT</c>) are
/// not functions: they stay evaluator nodes, as in PostgreSQL's grammar, because a calling
/// convention that evaluates every argument first would change which errors surface (owner decision
/// 66). The evaluator executes these forms directly.
/// </para>
/// </remarks>
internal static class SqlStandardLibrary
{
    internal static bool IsGrouping(string name) => name.Equals("GROUPING", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("GROUPING_ID", StringComparison.OrdinalIgnoreCase);

    /// <summary>The name of <c>COALESCE</c>, the special form the evaluator computes lazily.</summary>
    internal const string Coalesce = "COALESCE";

    private static IEnumerable<SqlFunction> TextFunctions()
    {
        foreach (string name in new[] { "TO_TSVECTOR", "TO_TSQUERY", "PLAINTO_TSQUERY", "PHRASETO_TSQUERY", "WEBSEARCH_TO_TSQUERY" })
        {
            var type = name == "TO_TSVECTOR" ? SqlType.TsVector : SqlType.TsQuery;
            yield return new SqlBuiltinScalarFunction(name, [SqlType.Text], type);
            yield return new SqlBuiltinScalarFunction(name, [SqlType.Text, SqlType.Text], type);
        }
        foreach (string name in new[] { "TS_RANK", "TS_RANK_CD" })
        {
            yield return new SqlBuiltinScalarFunction(name, [SqlType.TsVector, SqlType.TsQuery], SqlType.Real);
            yield return new SqlBuiltinScalarFunction(name, [SqlType.TsVector, SqlType.TsQuery, SqlType.Integer], SqlType.Real);
            yield return new SqlBuiltinScalarFunction(name, [SqlType.RankWeights, SqlType.TsVector, SqlType.TsQuery], SqlType.Real);
            yield return new SqlBuiltinScalarFunction(name, [SqlType.RankWeights, SqlType.TsVector, SqlType.TsQuery, SqlType.Integer], SqlType.Real);
        }
    }

    private static readonly DatabaseTypeInfo _textArray = new(DatabaseType.Array, elementType: SqlArrayFunction.TextElement);
    private static readonly DatabaseTypeInfo _integerArray = new(DatabaseType.Array, elementType: SqlArrayFunction.IntegerElement);

    // The built-ins, stateless and shared by every engine. Registration order is the order a
    // diagnostic lists overloads in: COUNT(*) before COUNT(value), as before.
    private static readonly SqlFunction[] _functions =
    [
        .. TextFunctions(),
        .. SqlSpatial.Functions(),
        new SqlBuiltinScalarFunction("UPPER", [SqlType.Text], SqlType.Text),
        new SqlBuiltinScalarFunction("LOWER", [SqlType.Text], SqlType.Text),
        new SqlBuiltinScalarFunction("LENGTH", [SqlType.Text], SqlType.Integer),
        new SqlBuiltinScalarFunction("ABS", [SqlType.TinyInt], SqlType.TinyInt),
        new SqlBuiltinScalarFunction("ABS", [SqlType.SmallInt], SqlType.SmallInt),
        new SqlBuiltinScalarFunction("ABS", [SqlType.Integer], SqlType.Integer),
        new SqlBuiltinScalarFunction("ABS", [SqlType.BigInt], SqlType.BigInt),
        new SqlBuiltinScalarFunction("ABS", [SqlType.Real], SqlType.Real),
        new SqlBuiltinScalarFunction("ABS", [SqlType.Double], SqlType.Double),
        new SqlBuiltinScalarFunction("ABS", [SqlType.Numeric], SqlType.Numeric),
        new SqlArrayAggregateFunction(SqlArrayFunction.TextElement),
        .. SqlRegexpFunction.Overloads("REGEXP_MATCH", SqlType.ForStorage(_textArray), 2, SqlType.Text, SqlType.Text, SqlType.Text),
        .. SqlRegexpFunction.Overloads("REGEXP_SPLIT_TO_ARRAY", SqlType.ForStorage(_textArray), 2, SqlType.Text, SqlType.Text, SqlType.Text),
        new SqlArrayFunction("CARDINALITY", 1, SqlArrayFunction.IntegerElement),
        new SqlArrayFunction("ARRAY_LENGTH", 2, SqlArrayFunction.IntegerElement),
        new SqlArrayFunction("ARRAY_POSITION", 2, SqlArrayFunction.IntegerElement),
        new SqlArrayFunction("ARRAY_POSITION", 3, SqlArrayFunction.IntegerElement),
        new SqlArrayFunction("ARRAY_POSITIONS", 2, _integerArray),
        new SqlArrayFunction("ARRAY_APPEND", 2, _textArray),
        new SqlArrayFunction("ARRAY_PREPEND", 2, _textArray),
        new SqlArrayFunction("ARRAY_CAT", 2, _textArray),
        new SqlArrayFunction("ARRAY_REMOVE", 2, _textArray),
        new SqlArrayFunction("ARRAY_REPLACE", 3, _textArray),
        new SqlArrayFunction("ARRAY_TO_STRING", 2, SqlArrayFunction.TextElement),
        new SqlArrayFunction("ARRAY_TO_STRING", 3, SqlArrayFunction.TextElement),
        new SqlArrayFunction("STRING_TO_ARRAY", 2, _textArray),
        new SqlArrayFunction("STRING_TO_ARRAY", 3, _textArray),
        new SqlBuiltinScalarFunction("CHAR_LENGTH", [SqlType.Text], SqlType.Integer),
        new SqlBuiltinScalarFunction("CHARACTER_LENGTH", [SqlType.Text], SqlType.Integer),
        new SqlBuiltinScalarFunction("TRIM", [SqlType.Text], SqlType.Text),
        new SqlBuiltinScalarFunction("TRIM", [SqlType.Text, SqlType.Text], SqlType.Text),
        new SqlBuiltinScalarFunction("LTRIM", [SqlType.Text], SqlType.Text),
        new SqlBuiltinScalarFunction("LTRIM", [SqlType.Text, SqlType.Text], SqlType.Text),
        new SqlBuiltinScalarFunction("RTRIM", [SqlType.Text], SqlType.Text),
        new SqlBuiltinScalarFunction("RTRIM", [SqlType.Text, SqlType.Text], SqlType.Text),
        new SqlBuiltinScalarFunction("SUBSTRING", [SqlType.Text, SqlType.BigInt], SqlType.Text),
        new SqlBuiltinScalarFunction("SUBSTRING", [SqlType.Text, SqlType.BigInt, SqlType.BigInt], SqlType.Text),
        new SqlBuiltinScalarFunction("REPLACE", [SqlType.Text, SqlType.Text, SqlType.Text], SqlType.Text),
        new SqlBuiltinScalarFunction("CONCAT", [SqlType.Any], SqlType.Text, nullBehavior: SqlNullBehavior.CalledOnNullInput, variadic: SqlType.Any),
        new SqlBuiltinScalarFunction("CONCAT_WS", [SqlType.Text, SqlType.Any], SqlType.Text, nullBehavior: SqlNullBehavior.CalledOnNullInput, variadic: SqlType.Any),
        new SqlBuiltinScalarFunction("POSITION", [SqlType.Text, SqlType.Text], SqlType.Integer),
        new SqlBuiltinScalarFunction("STRPOS", [SqlType.Text, SqlType.Text], SqlType.Integer),
        new SqlBuiltinScalarFunction("LEFT", [SqlType.Text, SqlType.BigInt], SqlType.Text),
        new SqlBuiltinScalarFunction("RIGHT", [SqlType.Text, SqlType.BigInt], SqlType.Text),
        new SqlBuiltinScalarFunction("LPAD", [SqlType.Text, SqlType.BigInt], SqlType.Text),
        new SqlBuiltinScalarFunction("LPAD", [SqlType.Text, SqlType.BigInt, SqlType.Text], SqlType.Text),
        new SqlBuiltinScalarFunction("RPAD", [SqlType.Text, SqlType.BigInt], SqlType.Text),
        new SqlBuiltinScalarFunction("RPAD", [SqlType.Text, SqlType.BigInt, SqlType.Text], SqlType.Text),
        .. SqlRegexpFunction.Overloads("REGEXP_LIKE", SqlType.Boolean, 2, SqlType.Text, SqlType.Text, SqlType.Text),
        .. SqlRegexpFunction.Overloads("REGEXP_REPLACE", SqlType.Text, 3,
            SqlType.Text, SqlType.Text, SqlType.Text, SqlType.Integer, SqlType.Integer, SqlType.Text),
        new SqlRegexpFunction("REGEXP_REPLACE", [SqlType.Text, SqlType.Text, SqlType.Text, SqlType.Text], SqlType.Text),
        .. SqlRegexpFunction.Overloads("REGEXP_COUNT", SqlType.Integer, 2,
            SqlType.Text, SqlType.Text, SqlType.Integer, SqlType.Text),
        .. SqlRegexpFunction.Overloads("REGEXP_INSTR", SqlType.Integer, 2,
            SqlType.Text, SqlType.Text, SqlType.Integer, SqlType.Integer, SqlType.Integer, SqlType.Text, SqlType.Integer),
        .. SqlRegexpFunction.Overloads("REGEXP_SUBSTR", SqlType.Text, 2,
            SqlType.Text, SqlType.Text, SqlType.Integer, SqlType.Integer, SqlType.Text, SqlType.Integer),
        new SqlBuiltinScalarFunction("REVERSE", [SqlType.Text], SqlType.Text),
        new SqlBuiltinScalarFunction("ROUND", [SqlType.AnyElement], SqlType.AnyElement),
        new SqlBuiltinScalarFunction("ROUND", [SqlType.AnyElement, SqlType.BigInt], SqlType.AnyElement),
        new SqlBuiltinScalarFunction("FLOOR", [SqlType.AnyElement], SqlType.AnyElement),
        new SqlBuiltinScalarFunction("CEILING", [SqlType.AnyElement], SqlType.AnyElement),
        new SqlBuiltinScalarFunction("CEIL", [SqlType.AnyElement], SqlType.AnyElement),
        new SqlBuiltinScalarFunction("POWER", [SqlType.AnyElement, SqlType.AnyNumeric], SqlType.AnyElement),
        new SqlBuiltinScalarFunction("SQRT", [SqlType.AnyNumeric], SqlType.Double),
        new SqlBuiltinScalarFunction("MOD", [SqlType.AnyElement, SqlType.AnyNumeric], SqlType.AnyElement),
        new SqlBuiltinScalarFunction("SIGN", [SqlType.AnyNumeric], SqlType.BigInt),
        new SqlBuiltinScalarFunction("EXP", [SqlType.AnyNumeric], SqlType.Double),
        new SqlBuiltinScalarFunction("LN", [SqlType.AnyNumeric], SqlType.Double),
        new SqlBuiltinScalarFunction("LOG10", [SqlType.AnyNumeric], SqlType.Double),
        new SqlBuiltinScalarFunction("CURRENT_DATE", [], SqlType.Date, SqlFunctionVolatility.Stable),
        new SqlBuiltinScalarFunction("CURRENT_TIME", [], SqlType.Time, SqlFunctionVolatility.Stable),
        new SqlBuiltinScalarFunction("CURRENT_TIMESTAMP", [], SqlType.TimestampTz, SqlFunctionVolatility.Stable),
        new SqlBuiltinScalarFunction("LOCALTIME", [], SqlType.Time, SqlFunctionVolatility.Stable),
        new SqlBuiltinScalarFunction("LOCALTIMESTAMP", [], SqlType.Timestamp, SqlFunctionVolatility.Stable),
        new SqlBuiltinScalarFunction("NOW", [], SqlType.TimestampTz, SqlFunctionVolatility.Stable),
        new SqlBuiltinScalarFunction("DATE_TRUNC", [SqlType.Text, SqlType.AnyElement], SqlType.AnyElement),
        new SqlBuiltinScalarFunction("ENUM_FIRST", [SqlType.Any], SqlType.Text, SqlFunctionVolatility.Stable, SqlNullBehavior.CalledOnNullInput),
        new SqlBuiltinScalarFunction("ENUM_LAST", [SqlType.Any], SqlType.Text, SqlFunctionVolatility.Stable, SqlNullBehavior.CalledOnNullInput),
        new SqlBuiltinScalarFunction("NEXTVAL", [SqlType.Any], SqlType.BigInt, SqlFunctionVolatility.Volatile),
        new SqlBuiltinScalarFunction("CURRVAL", [SqlType.Any], SqlType.BigInt, SqlFunctionVolatility.Volatile),
        new SqlBuiltinScalarFunction("SETVAL", [SqlType.Any, SqlType.BigInt], SqlType.BigInt, SqlFunctionVolatility.Volatile),
        new SqlBuiltinScalarFunction("SETVAL", [SqlType.Any, SqlType.BigInt, SqlType.Boolean], SqlType.BigInt, SqlFunctionVolatility.Volatile),
        new SqlBuiltinScalarFunction("LASTVAL", [], SqlType.BigInt, SqlFunctionVolatility.Volatile),
        new SqlBuiltinScalarFunction("GEN_RANDOM_UUID", [], SqlType.Uuid, SqlFunctionVolatility.Volatile),
        new SqlJsonScalarFunction(new("TO_JSON", SqlType.Json)),
        new SqlJsonScalarFunction(new("ARRAY_TO_JSON", SqlType.Json)),
        new SqlJsonScalarFunction(new("TO_JSONB", SqlType.Jsonb)),
        new SqlJsonScalarFunction(new("JSONB_BUILD_OBJECT", SqlType.Jsonb)),
        new SqlJsonScalarFunction(new("JSONB_BUILD_ARRAY", SqlType.Jsonb)),
        new SqlJsonScalarFunction(new("JSON_OBJECT", SqlType.Json)),
        new SqlJsonScalarFunction(new("JSON_ARRAY", SqlType.Json)),
        new SqlJsonAggregateFunction(new("JSONB_AGG", SqlType.Jsonb)),
        new SqlJsonAggregateFunction(new("JSONB_OBJECT_AGG", SqlType.Jsonb)),
        new SqlJsonAggregateFunction(new("JSON_OBJECTAGG", SqlType.Json)),
        new SqlJsonAggregateFunction(new("JSON_ARRAYAGG", SqlType.Json)),
        new SqlCountFunction(rows: true),
        new SqlCountFunction(rows: false),
        new SqlSumFunction(average: false, SqlType.Numeric),
        new SqlSumFunction(average: false, SqlType.Real),
        new SqlSumFunction(average: false, SqlType.Double),
        new SqlSumFunction(average: true, SqlType.Numeric),
        new SqlSumFunction(average: true, SqlType.Real),
        new SqlSumFunction(average: true, SqlType.Double),
        SqlAggregateFunction.Create<bool, bool, bool>("BOOL_AND", static () => true, static (state, value) => state && value, static state => state),
        SqlAggregateFunction.Create<bool, bool, bool>("EVERY", static () => true, static (state, value) => state && value, static state => state),
        SqlAggregateFunction.Create<bool, bool, bool>("BOOL_OR", static () => false, static (state, value) => state || value, static state => state),
        new SqlStatisticsFunction("STDDEV", sample: true, squareRoot: true),
        new SqlStatisticsFunction("STDDEV", sample: true, squareRoot: true, floating: true),
        new SqlStatisticsFunction("STDDEV_SAMP", sample: true, squareRoot: true),
        new SqlStatisticsFunction("STDDEV_SAMP", sample: true, squareRoot: true, floating: true),
        new SqlStatisticsFunction("STDDEV_POP", sample: false, squareRoot: true),
        new SqlStatisticsFunction("STDDEV_POP", sample: false, squareRoot: true, floating: true),
        new SqlStatisticsFunction("VARIANCE", sample: true, squareRoot: false),
        new SqlStatisticsFunction("VARIANCE", sample: true, squareRoot: false, floating: true),
        new SqlStatisticsFunction("VAR_SAMP", sample: true, squareRoot: false),
        new SqlStatisticsFunction("VAR_SAMP", sample: true, squareRoot: false, floating: true),
        new SqlStatisticsFunction("VAR_POP", sample: false, squareRoot: false),
        new SqlStatisticsFunction("VAR_POP", sample: false, squareRoot: false, floating: true),
        new SqlExtremumFunction(maximum: false),
        new SqlExtremumFunction(maximum: true),
        new SqlStringAggregateFunction("STRING_AGG", delimiter: true),
        new SqlStringAggregateFunction("LISTAGG", delimiter: true),
        new SqlStringAggregateFunction("LISTAGG", delimiter: false),
    ];

    /// <summary>The special forms: grammar, never catalog functions.</summary>
    private static readonly string[] _specialForms = ["COALESCE", "NULLIF", "GREATEST", "LEAST", "GROUPING", "GROUPING_ID", "CASE", "CAST", "EXTRACT"];

    /// <summary>
    /// Words the dialect gives a meaning that is not a call of a catalog function: quantifiers, and
    /// the date-time value functions written without parentheses.
    /// </summary>
    private static readonly string[] _reservedWords = ["ANY", "SOME", "LOCALTIME", "LOCALTIMESTAMP"];

    internal static bool IsCommonTypeForm(string name) => IsCoalesce(name) ||
        name.Equals("GREATEST", StringComparison.OrdinalIgnoreCase) || name.Equals("LEAST", StringComparison.OrdinalIgnoreCase);

    internal static bool IsEvaluatorForm(string name) => IsCommonTypeForm(name) ||
        name.Equals("NULLIF", StringComparison.OrdinalIgnoreCase) || name.Equals("EXTRACT", StringComparison.OrdinalIgnoreCase);

    /// <summary>Registers the built-ins through the public registration path.</summary>
    /// <param name="functions">The collection, empty.</param>
    internal static void Register(SqlFunctionCollection functions)
    {
        foreach (var function in _functions)
        {
            functions.Add(function);
        }
    }

    /// <summary>Whether a function instance is one of the built-ins.</summary>
    /// <param name="function">The function.</param>
    /// <returns><see langword="true"/> for a standard-library leaf.</returns>
    internal static bool Contains(SqlFunction function) => function is SqlJsonScalarFunction or SqlJsonAggregateFunction or SqlArrayAggregateFunction || Array.IndexOf(_functions, function) >= 0;

    // Match native identities, including the Boolean instances built through the application
    // factory. Floating SUM and AVG must preserve input order and cannot undo a rounded
    // addition. They use the same ordered or append-and-restart paths as other non-invertible calls.
    internal static bool IgnoresWindowOrdering(SqlAggregateFunction function)
        => function is SqlCountFunction or SqlSumFunction { IsFloating: false } or SqlExtremumFunction or SqlStatisticsFunction ||
            Contains(function) && function.Name is "BOOL_AND" or "BOOL_OR" or "EVERY";

    /// <summary>Whether a name is a built-in's, ignoring case.</summary>
    /// <param name="name">The name as written.</param>
    /// <returns><see langword="true"/> when the standard library registers a function of the name.</returns>
    internal static bool IsStandardName(string name)
    {
        foreach (var function in _functions)
        {
            if (string.Equals(function.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Finds the built-in overload of a function's name that takes some of the same calls: a call
    /// with a number of arguments both accept, or <c>name(*)</c> for two parameterless aggregates.
    /// Overlapping application registrations could replace a polymorphic built-in
    /// or make calls ambiguous, including calls in stored definitions.
    /// </summary>
    /// <param name="function">The function being registered.</param>
    /// <returns>The built-in it overlaps, or null.</returns>
    internal static SqlFunction? FindOverlap(SqlFunction function)
    {
        foreach (var builtin in _functions)
        {
            if (string.Equals(builtin.Name, function.Name, StringComparison.OrdinalIgnoreCase) && TakeSameCalls(builtin, function))
            {
                return builtin;
            }
        }

        return null;
    }

    /// <summary>
    /// Whether a built-in overload of a call's name accepts the call's shape: its number of
    /// arguments, or its <c>*</c>. Such a call resolves to a built-in on every engine.
    /// </summary>
    /// <param name="name">The name as written.</param>
    /// <param name="arguments">The call's arguments.</param>
    /// <returns><see langword="true"/> when a standard-library overload takes the call.</returns>
    internal static bool AcceptsShape(string name, IReadOnlyList<SqlExpression> arguments)
    {
        foreach (var builtin in _functions)
        {
            if (string.Equals(builtin.Name, name, StringComparison.OrdinalIgnoreCase) && SqlFunctionResolver.AcceptsShape(builtin, arguments))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The special forms, which are grammar and never catalog functions, including GROUPING and its alias.</summary>
    internal static IReadOnlyList<string> SpecialForms { get; } = Array.AsReadOnly(_specialForms);

    /// <summary>Whether a call names <c>COALESCE</c>.</summary>
    /// <param name="name">The name as written.</param>
    /// <returns><see langword="true"/> for <c>COALESCE</c>, ignoring case.</returns>
    internal static bool IsCoalesce(string name) => string.Equals(name, Coalesce, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the SQL dialect declares an executable function or recognizes an unsupported
    /// spelling (<c>RANK</c>, <c>LEAD</c>, ...). Unsupported calls already carry a
    /// parse-time CK00001; only names in neither list are unknown (#1068, #1103). Read on
    /// the failure path only, for a name the catalog does not hold.
    /// </summary>
    /// <param name="name">The name as written.</param>
    /// <returns><see langword="true"/> when the SQL profile declares the name.</returns>
    internal static bool IsDeclaredName(string name)
    {
        var profile = SqlLanguageProfile.Instance;
        var comparison = profile.IsCaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        foreach (string declared in profile.Functions)
        {
            if (string.Equals(declared, name, comparison))
            {
                return true;
            }
        }

        return SqlLanguageProfile.RecognizedUnsupportedVocabulary.Any(declared => string.Equals(declared, name, comparison));
    }

    /// <summary>
    /// Checks a function name: an identifier (a letter or underscore, then letters, digits and
    /// underscores, as the lexer reads one) that is neither a special form, a SQL keyword, a name
    /// the dialect reserves for a window operator or a deferred built-in (<c>RANK</c>, <c>LEAD</c>,
    /// <c>FIRST_VALUE</c>, ...), a type name (<c>INT</c>, <c>DATE</c>, ...) nor a quantifier or
    /// date-time value function (<c>ANY</c>, <c>SOME</c>, <c>LOCALTIMESTAMP</c>, ...). A reserved
    /// name an application took would fail its build the day the engine ships the built-in, and a
    /// type or quantifier name collides with grammar the dialect will parse.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <param name="sqlDefined">Whether the SQL parser already read the name, including delimiters.</param>
    /// <exception cref="ArgumentException">The name breaks a rule.</exception>
    internal static void ValidateName(string name, bool sqlDefined = false)
    {
        if (!sqlDefined && (name.Length == 0 || !(char.IsLetter(name[0]) || name[0] == '_')))
        {
            throw new ArgumentException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StandardLibraryValidateNameArgument, name), nameof(name));
        }
        foreach (char character in name)
        {
            if (!sqlDefined && !(char.IsLetterOrDigit(character) || character == '_'))
            {
                throw new ArgumentException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StandardLibraryValidateNameArgument2, name), nameof(name));
            }
        }
        foreach (string form in _specialForms)
        {
            if (string.Equals(form, name, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StandardLibraryValidateNameArgument3, name), nameof(name));
            }
        }
        foreach (string keyword in SqlLanguageProfile.Instance.Keywords)
        {
            if (string.Equals(keyword, name, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StandardLibraryValidateNameArgument4, name), nameof(name));
            }
        }
        foreach (string reserved in _reservedWords)
        {
            if (string.Equals(reserved, name, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StandardLibraryValidateNameArgument5, name), nameof(name));
            }
        }
        if (_functions.Any(function => function is SqlBuiltinScalarFunction && string.Equals(function.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StandardLibraryValidateNameArgument6, name), nameof(name));
        }
        if (SqlTypeNames.TryResolve(name, out _))
        {
            throw new ArgumentException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StandardLibraryValidateNameArgument7, name), nameof(name));
        }
        if (!IsStandardName(name) && IsDeclaredName(name))
        {
            throw new ArgumentException(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StandardLibraryValidateNameArgument8, name), nameof(name));
        }
    }

    /// <summary>Whether two overloads of one name take some of the same calls.</summary>
    private static bool TakeSameCalls(SqlFunction left, SqlFunction right)
    {
        bool leftStar = IsCalledWithStar(left);
        bool rightStar = IsCalledWithStar(right);
        if (leftStar || rightStar)
        {
            return leftStar && rightStar;
        }

        int leftFixed = left.ParameterTypes.Length;
        int rightFixed = right.ParameterTypes.Length;
        return (left.VariadicParameter is null, right.VariadicParameter is null) switch
        {
            (true, true) => leftFixed == rightFixed,
            (false, true) => rightFixed >= leftFixed,
            (true, false) => leftFixed >= rightFixed,
            _ => true,
        };

        // A parameterless aggregate is called as name(*), and nothing else is.
        static bool IsCalledWithStar(SqlFunction function)
            => function.Kind == SqlFunctionKind.Aggregate && function.ParameterTypes.Length == 0 && function.VariadicParameter is null;
    }
}
