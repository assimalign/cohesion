using System;
using System.Globalization;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>A strict PostgreSQL scalar regular-expression overload.</summary>
internal sealed class SqlRegexpFunction : SqlScalarFunction
{
    internal SqlRegexpFunction(string name, ReadOnlySpan<SqlType> parameters, SqlType result)
        : base(name, parameters, result, SqlFunctionVolatility.Immutable)
    {
        int flagPosition = name switch
        {
            "REGEXP_LIKE" => 2,
            "REGEXP_COUNT" => 3,
            "REGEXP_SUBSTR" => 4,
            "REGEXP_REPLACE" when parameters.Length == 4 && parameters[3] == SqlType.Text => 3,
            _ => 5,
        };
        FlagsIndex = flagPosition < parameters.Length ? flagPosition : -1;
        DefinitionKey = SqlDefinitionBinder.Key(this);
    }

    internal int FlagsIndex { get; }
    internal bool Positions => Name != "REGEXP_LIKE";
    internal string DefinitionKey { get; }

    // Each optional argument in pg_proc adds one concrete overload. Keep that identity
    // for view pins, argument coercions and result metadata, including replace's TEXT fourth argument.
    internal static SqlRegexpFunction[] Overloads(string name, SqlType result, int minimum, params SqlType[] parameters)
    {
        var overloads = new SqlRegexpFunction[parameters.Length - minimum + 1];
        for (int count = minimum; count <= parameters.Length; count++)
        { overloads[count - minimum] = new SqlRegexpFunction(name, parameters.AsSpan(0, count), result); }
        return overloads;
    }

    protected override SqlValue InvokeCore(scoped in SqlArguments arguments)
    {
        var token = arguments.Context.CancellationToken;
        token.ThrowIfCancellationRequested();
        SqlRegexCache.ValidateCollation(arguments.Context.Collation);
        bool replace = Name == "REGEXP_REPLACE";
        int first = replace ? 3 : 2;
        int start = Number(in arguments, first, 1);
        int occurrence = Number(in arguments, first + 1, 1);
        int endOption = Name == "REGEXP_INSTR" ? Number(in arguments, 4, 0) : 0;
        int subexpression = Name switch
        {
            "REGEXP_INSTR" => Number(in arguments, 6, 0),
            "REGEXP_SUBSTR" => Number(in arguments, 5, 0),
            _ => 0,
        };

        var options = FlagsIndex < 0 ? default : SqlRegexOptions.Parse(arguments.GetString(FlagsIndex), Name);
        if (replace && options.Global && arguments.Count == 4) { occurrence = 0; }
        var active = SqlJsonPathExecution.ActiveRegexCache;
        using var standalone = active is null ? new SqlRegexCache(null, 64L * 1024 * 1024, token) : null;
        var cache = active ?? standalone!;
        string subject = arguments.GetString(0);
        var compiled = cache.GetScalar(arguments.GetString(1), options, Positions);
        if (!Positions) { return SqlValue.FromBoolean(cache.Match(compiled, subject)); }
        string? replacement = replace ? arguments.GetString(2) : null;
        return SqlValue.FromObject(cache.Evaluate(compiled, Name, subject, replacement, start, occurrence, endOption, subexpression));
    }

    private int Number(scoped in SqlArguments arguments, int index, int fallback)
    {
        if (index >= arguments.Count || ParameterAt(index) != SqlType.Integer) { return fallback; }
        int value = arguments.GetInt32(index);
        ValidateNumber(index, value);
        return value;
    }

    internal void ValidateNumber(int index, int value)
    {
        int first = Name == "REGEXP_REPLACE" ? 3 : 2;
        string? invalid = (index - first) switch
        {
            0 when value <= 0 => "start",
            1 when value < 0 || value == 0 && Name != "REGEXP_REPLACE" => "n",
            2 when Name == "REGEXP_INSTR" && value is not (0 or 1) => "endoption",
            > 1 when value < 0 => "subexpr",
            _ => null,
        };
        if (invalid is not null)
        { throw new SqlPlanningException("CS02090", string.Format(CultureInfo.InvariantCulture, ErrorMessages.RegexArgument, invalid, value)); }
    }
}
