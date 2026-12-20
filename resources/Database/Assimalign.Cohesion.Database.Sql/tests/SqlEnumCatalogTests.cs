using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Language;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Checks enum arguments at each catalog and operator input through a SQL session.
/// </summary>
public sealed class SqlEnumCatalogTests
{
    private readonly ITestOutputHelper _output;

    /// <summary>
    /// Records coverage and SQL diagnostic counts for the catalog.
    /// </summary>
    /// <param name="output">The test output sink.</param>
    public SqlEnumCatalogTests(ITestOutputHelper output) { _output = output; }

    /// <summary>
    /// Validates each control before substituting five forms of enum expression at every position.
    /// </summary>
    /// <returns>The asynchronous catalog check.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Every argument position accepts enums or gives a coded SQL error")]
    public async Task Execute_EnumInEveryPosition_ShouldReturnRowsOrSqlDiagnostics()
    {
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TYPE mood AS ENUM ('sad','ok','happy')");
        await ExecuteAsync(session, "CREATE DOMAIN feeling AS mood");
        await ExecuteAsync(session, "CREATE TABLE t(id INT PRIMARY KEY,v mood,d feeling)");
        await ExecuteAsync(session, "INSERT INTO t VALUES(1,'sad','happy'),(2,'happy','sad'),(3,NULL,NULL)");
        await ExecuteAsync(session, "CREATE DOMAIN word AS TEXT");
        await ExecuteAsync(session, "CREATE FUNCTION text_value(x TEXT) RETURNS TEXT RETURN x");
        await ExecuteAsync(session, "CREATE FUNCTION word_value(x word) RETURNS TEXT RETURN x");
        await ExecuteAsync(session, "CREATE FUNCTION enum_value(x mood) RETURNS mood RETURN x");
        await ExecuteAsync(session, "CREATE FUNCTION text_rows(x TEXT) RETURNS SETOF TEXT LANGUAGE SQL BEGIN ATOMIC SELECT x; END");
        await ExecuteAsync(session, "CREATE SEQUENCE sad");
        await ExecuteAsync(session, "CREATE SEQUENCE happy");
        await ExecuteAsync(session, "CREATE SEQUENCE ok");
        await RowsAsync(session, "SELECT nextval('sad'), nextval('happy'), nextval('ok')");
        string[] inputs = ["v", "'sad'::mood", "COALESCE(v,'ok'::mood)", "d", "NULL::mood"];
        var invalidControls = new List<string>();
        var errors = new SortedDictionary<string, int>(StringComparer.Ordinal);
        int positions = 0, successes = 0, controls = 0;

        // A valid control prevents a syntax error, a bad sibling argument or
        // an absent overload from counting as coverage. Drain lazy results too.
        foreach (var probe in Probes(engine.Functions))
        {
            string control = probe.Render();
            if (await ExecuteProbeAsync(session, control) is { } failure) { invalidControls.Add($"{failure} {control}"); }
            controls++;
            for (int i = 0; i < probe.Arguments.Length; i++)
            {
                positions++;
                foreach (string input in inputs)
                {
                    string sql = probe.Render(i, input);
                    string? code = await ExecuteProbeAsync(session, sql);
                    if (code is null) { successes++; }
                    else
                    {
                        errors[code] = errors.GetValueOrDefault(code) + 1;
                    }
                }
            }
        }

        int refused = errors.Values.Sum();
        _output.WriteLine($"{engine.Functions.Count} catalog signatures, {controls} controls, {positions} positions.");
        _output.WriteLine($"{successes + refused} enum calls, {successes} succeeded, {refused} refused.");
        foreach (var pair in errors) { _output.WriteLine($"{pair.Key} {pair.Value}"); }
        invalidControls.ShouldBeEmpty();
        (successes + refused).ShouldBe(inputs.Length * positions);
        successes.ShouldBeGreaterThan(0);
        refused.ShouldBeGreaterThan(0);
    }

    private static async Task<string?> ExecuteProbeAsync(SqlDatabaseSession session, string sql)
    {
        string? code;
        try
        {
            var result = await ExecuteAsync(session, sql);
            if (result is DatabaseResultSet rows)
            {
                await using (rows)
                {
                    await foreach (var row in rows.GetRowsAsync(CancellationToken.None))
                    {
                        for (int i = 0; i < row.FieldCount; i++) { (row.GetValue(i) is SqlEnumValue).ShouldBeFalse(sql); }
                    }
                }
                return null;
            }
            result.Status.ShouldBe(DatabaseResultStatus.Error, sql);
            code = result.Diagnostics.FirstOrDefault()?.Code;
        }
        catch (DatabaseException error)
        {
            code = error.Diagnostics.FirstOrDefault()?.Code;
            // The function ABI can wrap a CLR cast failure with a generic code.
            (error.GetBaseException() is InvalidCastException).ShouldBeFalse(sql);
        }
        code.ShouldNotBeNullOrEmpty(sql);
        code.ShouldMatch(@"^C[SK]\d{5}$", sql);
        code.ShouldNotBe("CS05007", sql);
        return code;
    }

    private sealed record Probe(string Format, params string[] Arguments)
    {
        internal string Render(int index = -1, string value = "")
        {
            var arguments = (string[])Arguments.Clone();
            if (index >= 0) { arguments[index] = value; }
            return string.Format(CultureInfo.InvariantCulture, Format, arguments);
        }
    }

    private static IEnumerable<Probe> Probes(SqlFunctionCatalog catalog)
    {
        // These are the same overloads and forms that populate COHESION_SCHEMA.FUNCTIONS.
        var signatures = new HashSet<string>(StringComparer.Ordinal);
        foreach (var function in catalog)
        {
            var args = Examples(function);
            int count = function.Parameters.Count;
            if (function.VariadicParameter is null) { args.Length.ShouldBe(count, function.Name); }
            else { args.Length.ShouldBeGreaterThan(count, function.Name); }
            string list = string.Join(", ", Enumerable.Range(0, args.Length).Select(i => "{" + i + "}"));
            string call = function.Name switch
            {
                "CURRENT_DATE" or "CURRENT_TIME" or "CURRENT_TIMESTAMP" or "LOCALTIME" or "LOCALTIMESTAMP" => function.Name,
                "COUNT" when count == 0 => "COUNT(*)",
                "POSITION" => "POSITION({0} IN {1})",
                "JSON_OBJECT" or "JSON_OBJECTAGG" => function.Name + "({0} VALUE {1})",
                "LISTAGG" => $"LISTAGG({list}) WITHIN GROUP (ORDER BY id)",
                _ => $"{function.Name}({list})",
            };
            var control = new Probe($"SELECT {call} FROM t", args);
            // An added overload needs a distinguishing control of its own.
            signatures.Add(control.Render()).ShouldBeTrue(control.Render());
            yield return control;
            if (function.Kind == SqlFunctionKind.Aggregate)
            {
                yield return new($"SELECT {call} FILTER (WHERE id > 0) OVER () FROM t", args);
                if (count > 0 && function.Name is not ("JSON_OBJECTAGG" or "JSON_ARRAYAGG"))
                {
                    string distinct = function.Name == "LISTAGG"
                        ? $"LISTAGG(DISTINCT {list}) WITHIN GROUP (ORDER BY {{0}})"
                        : call.Insert(function.Name.Length + 1, "DISTINCT ");
                    yield return new($"SELECT {distinct} FROM t", args);
                    if (function.Name != "LISTAGG")
                    { yield return new($"SELECT {function.Name}({list} ORDER BY id) FILTER (WHERE id > 0) FROM t", args); }
                }
            }
        }

        foreach (string name in SqlStandardLibrary.SpecialForms)
        {
            yield return name switch
            {
                "CASE" => new("SELECT CASE WHEN {0} THEN {1} ELSE {2} END FROM t", "TRUE", "'ok'", "'sad'"),
                "CAST" => new("SELECT CAST({0} AS TEXT) FROM t", "1"),
                "EXTRACT" => new("SELECT EXTRACT(YEAR FROM {0}) FROM t", "DATE '2000-01-01'"),
                "GROUPING" or "GROUPING_ID" => new($"SELECT {name}({{0}}) FROM t GROUP BY {{0}}", "id"),
                "COALESCE" or "GREATEST" or "LEAST" or "NULLIF" => new($"SELECT {name}({{0}},{{1}}) FROM t", "'ok'", "'sad'"),
                _ => throw new InvalidOperationException(name),
            };
        }

        foreach (string name in SqlTableFunctions.Names)
        {
            switch (name)
            {
                case "REGEXP_MATCHES" or "REGEXP_SPLIT_TO_TABLE":
                    yield return new($"SELECT * FROM t, {name}({{0}},{{1}}) u", "'sad'", "'a'");
                    yield return new($"SELECT * FROM t, {name}({{0}},{{1}},{{2}}) u", "'sad'", "'a'", "'i'");
                    break;
                case "GENERATE_SERIES":
                    yield return new("SELECT * FROM t, generate_series({0},{1}) u", "1", "2");
                    yield return new("SELECT * FROM t, generate_series({0},{1},{2}) u", "1", "2", "1");
                    break;
                case "UNNEST":
                    yield return new("SELECT * FROM t, unnest({0},{1}) u", "ARRAY[1]", "ARRAY[2]");
                    break;
                default: throw new InvalidOperationException(name);
            }
        }

        yield return new("SELECT {0} AND {1} FROM t", "TRUE", "TRUE");
        yield return new("SELECT {0} OR {1} FROM t", "FALSE", "FALSE");
        foreach (var op in Enum.GetValues<SqlBinaryOperator>()) { yield return Binary(op); }
        foreach (var op in Enum.GetValues<SqlUnaryOperator>())
        {
            yield return op switch
            {
                SqlUnaryOperator.Plus => new("SELECT +{0} FROM t", "1"),
                SqlUnaryOperator.Negate => new("SELECT -{0} FROM t", "1"),
                SqlUnaryOperator.BitwiseNot => new("SELECT ~{0} FROM t", "1"),
                SqlUnaryOperator.QueryNot => new("SELECT !!({0}) FROM t", "to_tsquery('sad')"),
                SqlUnaryOperator.Not => new("SELECT NOT {0} FROM t", "TRUE"),
                _ => throw new InvalidOperationException(op.ToString()),
            };
        }

        yield return new("SELECT text_value({0}) FROM t", "'sad'");
        yield return new("SELECT word_value({0}) FROM t", "'sad'");
        yield return new("SELECT enum_value({0}) FROM t", "'sad'");
        yield return new("SELECT * FROM t, text_rows({0}) u", "'sad'");
        yield return new("SELECT * FROM t, unnest({0}) u", "ARRAY[1]");
        yield return new("SELECT CASE {0} WHEN {1} THEN {2} ELSE {3} END FROM t", "'sad'", "'ok'", "'sad'", "'ok'");
        foreach (string pattern in new[] { "LIKE", "ILIKE", "SIMILAR TO" })
        { yield return new($"SELECT {{0}} {pattern} {{1}} ESCAPE {{2}} FROM t", "'sad'", "'s%'", "'!'"); }
        yield return new("SELECT {0} IS JSON FROM t", "'1'");
        yield return new("SELECT {0} IS JSON OBJECT WITH UNIQUE KEYS FROM t", "'{}'");
        yield return new("SELECT {0}::regclass FROM t", "'sad'");
        yield return new("SELECT {0} != {1} FROM t", "'sad'", "'ok'");
        yield return new("SELECT {0} COLLATE binary FROM t", "'a'");
        yield return new("SELECT {0} BETWEEN {1} AND {2} FROM t", "'ok'", "'sad'", "'happy'");
        yield return new("SELECT {0} IS DISTINCT FROM {1} FROM t", "'sad'", "'ok'");
        yield return new("SELECT {0} IN ({1},{2}) FROM t", "'happy'", "'sad'", "'ok'");
        yield return new("SELECT {0} = ANY({1}) FROM t", "'ok'", "ARRAY['ok']");
        yield return new("SELECT {0} <> ALL(SELECT {1}) FROM t", "'ok'", "'sad'");
        yield return new("SELECT {0} IS NULL FROM t", "1");
        yield return new("SELECT {0} IS TRUE FROM t", "TRUE");
        yield return new("SELECT ARRAY[{0},{1}] FROM t", "'sad'", "'ok'");
        yield return new("SELECT ({0})[{1}] FROM t", "ARRAY[1]", "1");
        yield return new("SELECT ({0})[{1}:{2}] FROM t", "ARRAY[1]", "1", "1");
        yield return new("SELECT {0} @@ {1} FROM t", "to_tsquery('sad')", "to_tsvector('sad')");
        yield return new("SELECT {0} @@ {1} FROM t", "'sad'::text", "to_tsquery('sad')");
        yield return new("SELECT {0} && {1} FROM t", "to_tsquery('sad')", "to_tsquery('ok')");
        yield return new("SELECT {0} || {1} FROM t", "to_tsquery('sad')", "to_tsquery('ok')");
        yield return new("SELECT {0} || {1} FROM t", "ARRAY['a']", "ARRAY['b']");
        yield return new("SELECT {0} || {1} FROM t", "'{}'::jsonb", "'{}'::jsonb");
        yield return new("SELECT {0} @> {1} FROM t", "ARRAY[1]", "ARRAY[2]");
        yield return new("SELECT {0} <@ {1} FROM t", "ARRAY[1]", "ARRAY[2]");
        foreach (string arrow in new[] { "->", "->>" })
        { yield return new($"SELECT {{0}} {arrow} {{1}} FROM t", "'{}'::json", "'sad'"); }
        foreach (string name in new[] { "JSON_EXISTS", "JSON_VALUE", "JSON_QUERY" })
        { yield return new($"SELECT {name}({{0}},{{1}} PASSING {{2}} AS x) FROM t", "'1'", "'$x'", "'sad'"); }
        yield return new("SELECT JSON_VALUE('[]', '$[0]' DEFAULT {0} ON EMPTY DEFAULT {1} ON ERROR) FROM t", "'a'", "'b'");
        yield return new("SELECT * FROM t, JSON_TABLE({0},{1} PASSING {2} AS x COLUMNS (n INT PATH '$')) j", "'1'", "'$'", "1");
        foreach (string name in new[] { "ROW_NUMBER", "RANK", "DENSE_RANK", "PERCENT_RANK", "CUME_DIST" })
        { yield return new($"SELECT {name}() OVER (PARTITION BY {{0}} ORDER BY {{1}}) FROM t", "id", "id"); }
        foreach (string name in new[] { "LAG", "LEAD" })
        {
            yield return new($"SELECT {name}({{0}}) OVER (ORDER BY id) FROM t", "'ok'");
            yield return new($"SELECT {name}({{0}},{{1}}) OVER (ORDER BY id) FROM t", "'ok'", "1");
            yield return new($"SELECT {name}({{0}},{{1}},{{2}}) OVER (ORDER BY id) FROM t", "'ok'", "1", "'sad'");
        }
        foreach (string name in new[] { "FIRST_VALUE", "LAST_VALUE", "NTILE" })
        { yield return new($"SELECT {name}({{0}}) OVER (ORDER BY id) FROM t", "1"); }
        yield return new("SELECT NTH_VALUE({0},{1}) OVER (ORDER BY id) FROM t", "'sad'", "1");
    }

    private static string[] Examples(SqlFunction function)
    {
        const string array = "ARRAY['sad','ok']";
        int count = function.Parameters.Count;
        return function.Name switch
        {
            "CURRENT_DATE" or "CURRENT_TIME" or "CURRENT_TIMESTAMP" or "LOCALTIME" or "LOCALTIMESTAMP" or
                "NOW" or "LASTVAL" or "GEN_RANDOM_UUID" => [],
            "NEXTVAL" or "CURRVAL" => ["'sad'"],
            "TO_TSVECTOR" or "TO_TSQUERY" or "PLAINTO_TSQUERY" or "PHRASETO_TSQUERY" or "WEBSEARCH_TO_TSQUERY" =>
                count == 1 ? ["'sad'"] : ["'english'", "'sad'"],
            "TS_RANK" or "TS_RANK_CD" => function.Parameters.Select(p =>
                p == SqlType.RankWeights ? "ARRAY[0.1,0.2,0.4,1]::real[]" :
                p == SqlType.TsVector ? "to_tsvector('sad')" : p == SqlType.TsQuery ? "to_tsquery('sad')" : "1").ToArray(),
            // The shared model only has XY positions. NULL exercises the strict
            // three-argument overload without requesting a Z coordinate.
            "ST_MAKEPOINT" when count == 3 => ["1", "2", "NULL"],
            "ST_GEOMFROMGEOJSON" => ["ST_AsGeoJSON(ST_Point(1,2))"],
            _ when function.Name.StartsWith("ST_", StringComparison.Ordinal) => function.Parameters.Select((p, i) =>
                p == SqlType.Geometry ? "ST_Point(1,2,4326)" :
                p == SqlType.Geography ? "ST_GeogFromText('POINT(1 2)')" :
                p == SqlType.Binary ? "ST_AsEWKB(ST_Point(1,2,4326))" :
                p == SqlType.Text ? "'POINT(1 2)'" :
                p == SqlType.Boolean ? "true" :
                p == SqlType.Integer ? "4326" : (i + 1).ToString(CultureInfo.InvariantCulture)).ToArray(),
            "ENUM_FIRST" or "ENUM_LAST" => ["NULL::mood"],
            "SETVAL" => count == 2 ? ["'sad'", "1"] : ["'sad'", "1", "TRUE"],
            "DATE_TRUNC" => ["'day'", "TIMESTAMP '2000-01-01 00:00:00'"],
            "COUNT" when count == 0 => [],
            "COUNT" or "MIN" or "MAX" or "FLOOR" or "CEILING" or "CEIL" or
                "SQRT" or "SIGN" or "EXP" or "LN" or "LOG10" or "ARRAY_AGG" => ["1"],
            "ROUND" or "POWER" or "MOD" => count == 1 ? ["1"] : ["2", "1"],
            "BOOL_AND" or "BOOL_OR" or "EVERY" => ["TRUE"],
            "ABS" or "SUM" or "AVG" or "STDDEV" or "STDDEV_POP" or "STDDEV_SAMP" or "VARIANCE" or "VAR_POP" or "VAR_SAMP" =>
                [$"2::{function.Parameters[0].Name}"],
            "STRING_AGG" or "LISTAGG" => count == 1 ? ["'sad'"] : ["'sad'", "','"],
            "CARDINALITY" or "ARRAY_TO_JSON" => [array],
            "ARRAY_LENGTH" => [array, "1"],
            "ARRAY_POSITION" when count == 3 => [array, "'sad'", "1"],
            "ARRAY_POSITIONS" or "ARRAY_POSITION" or "ARRAY_REMOVE" or "ARRAY_APPEND" => [array, "'sad'"],
            "ARRAY_PREPEND" => ["'sad'", array],
            "ARRAY_CAT" => [array, array],
            "ARRAY_REPLACE" => [array, "'sad'", "'ok'"],
            "ARRAY_TO_STRING" => count == 2 ? [array, "','"] : [array, "','", "'ok'"],
            "STRING_TO_ARRAY" => count == 2 ? ["'a,b'", "','"] : ["'a,b'", "','", "'ok'"],
            "TO_JSON" or "TO_JSONB" or "JSONB_AGG" or "JSON_ARRAYAGG" => ["1"],
            "JSON_OBJECTAGG" or "JSON_OBJECT" or "JSONB_OBJECT_AGG" => ["'key'", "1"],
            "JSONB_BUILD_OBJECT" => ["'key'", "1", "'next'", "2"],
            "JSONB_BUILD_ARRAY" or "JSON_ARRAY" => ["1", "2"],
            "CONCAT" or "CONCAT_WS" => ["','", "'a'", "'b'"],
            "UPPER" or "LOWER" or "CHAR_LENGTH" or "CHARACTER_LENGTH" or "LENGTH" or "REVERSE" or "LEFT" or "RIGHT" or
                "LTRIM" or "RTRIM" or "TRIM" or "LPAD" or "RPAD" or "SUBSTRING" or "REPLACE" or "POSITION" or "STRPOS" or
                "REGEXP_MATCH" or "REGEXP_SPLIT_TO_ARRAY" or "REGEXP_LIKE" or "REGEXP_REPLACE" or "REGEXP_COUNT" or
                "REGEXP_INSTR" or "REGEXP_SUBSTR" => function.Parameters.Select((p, i) => p != SqlType.Text ? "1"
                    : i == 0 ? "'sad'" : i == 1 ? "'a'" : "'i'").ToArray(),
            _ => throw new InvalidOperationException(function.Name),
        };
    }

    private static Probe Binary(SqlBinaryOperator op)
    {
        const string json = """'{"sad":1}'::jsonb""";
        return op switch
        {
            SqlBinaryOperator.Add => Pair("+"),
            SqlBinaryOperator.Subtract => Pair("-"),
            SqlBinaryOperator.Multiply => Pair("*"),
            SqlBinaryOperator.Divide => Pair("/"),
            SqlBinaryOperator.Modulo => Pair("%"),
            SqlBinaryOperator.BitwiseAnd => Pair("&"),
            SqlBinaryOperator.BitwiseOr => Pair("|"),
            SqlBinaryOperator.BitwiseXor => Pair("#"),
            SqlBinaryOperator.ShiftLeft => Pair("<<"),
            SqlBinaryOperator.ShiftRight => Pair(">>"),
            SqlBinaryOperator.Equal => Pair("=", "'sad'", "'ok'"),
            SqlBinaryOperator.NotEqual => Pair("<>", "'sad'", "'ok'"),
            SqlBinaryOperator.LessThan => Pair("<", "'sad'", "'ok'"),
            SqlBinaryOperator.GreaterThan => Pair(">", "'sad'", "'ok'"),
            SqlBinaryOperator.LessOrEqual => Pair("<=", "'sad'", "'ok'"),
            SqlBinaryOperator.GreaterOrEqual => Pair(">=", "'sad'", "'ok'"),
            SqlBinaryOperator.DoublePipe => Pair("||", "'a'", "'b'"),
            SqlBinaryOperator.RegexMatch => Pair("~", "'sad'", "'s'"),
            SqlBinaryOperator.RegexMatchInsensitive => Pair("~*", "'sad'", "'S'"),
            SqlBinaryOperator.RegexNotMatch => Pair("!~", "'sad'", "'s'"),
            SqlBinaryOperator.RegexNotMatchInsensitive => Pair("!~*", "'sad'", "'S'"),
            SqlBinaryOperator.JsonAccess => Pair("->", json, "'sad'"),
            SqlBinaryOperator.JsonTextAccess => Pair("->>", json, "'sad'"),
            SqlBinaryOperator.Contains => Pair("@>", json, json),
            SqlBinaryOperator.ContainedBy => Pair("<@", json, json),
            SqlBinaryOperator.JsonExists => Pair("?", json, "'sad'"),
            SqlBinaryOperator.JsonExistsAny => Pair("?|", json, "ARRAY['sad']"),
            SqlBinaryOperator.JsonExistsAll => Pair("?&", json, "ARRAY['sad']"),
            SqlBinaryOperator.TextMatch => Pair("@@", "to_tsvector('sad')", "to_tsquery('sad')"),
            SqlBinaryOperator.QueryPhrase => Pair("<->", "to_tsquery('sad')", "to_tsquery('ok')"),
            SqlBinaryOperator.DoubleAmpersand => Pair("&&", "ARRAY[1]", "ARRAY[2]"),
            _ => throw new InvalidOperationException(op.ToString()),
        };

        static Probe Pair(string token, string left = "2", string right = "1")
            => new($"SELECT {{0}} {token} {{1}} FROM t", left, right);
    }
}
