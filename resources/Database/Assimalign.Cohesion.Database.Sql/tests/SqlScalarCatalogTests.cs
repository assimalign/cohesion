using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlScalarCatalogTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Built-in scalar names reject application and SQL overloads at every arity")]
    [InlineData("uPpEr")]
    [InlineData("LoWeR")]
    [InlineData("length")]
    [InlineData("Abs")]
    [InlineData("char_length")]
    [InlineData("round")]
    public async Task Add_ReservedName_ShouldRejectEverySignature(string name)
    {
        // Arrange
        var builder = SqlDatabaseEngine.CreateBuilder("scalar-registration");
        int initial = builder.Functions.Count;
        SqlFunction[] candidates =
        [
            new NiladicFunction(name),
            SqlScalarFunction.Create(name, static (string a) => a),
            SqlScalarFunction.Create(name, static (string a, long b) => a),
            SqlAggregateFunction.Create<long, long, long>(name, static () => 0L, static (total, n) => total + n, static total => total),
        ];

        // Act and assert
        foreach (var candidate in candidates)
        {
            var failure = Should.Throw<ArgumentException>(() => builder.Functions.Add(candidate));
            failure.ParamName.ShouldBe("name");
            failure.Message.ShouldStartWith($"'{name}' is reserved for a SQL built-in function and cannot be registered by an application.", Case.Sensitive);
            builder.Functions.Count.ShouldBe(initial);
        }
        await using var engine = await builder.BuildAsync();
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        (await ExecuteAsync(session, $"CREATE FUNCTION {name}(a TEXT, b INTEGER, c INTEGER) RETURNS TEXT IMMUTABLE RETURN a", "")).ShouldBe("CS03065");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Scalar catalog entries declare concrete input and output types")]
    public void Catalog_ScalarOverloads_ShouldUseDeclaredTypes()
    {
        // Arrange
        var catalog = SqlFunctionCatalog.Standard;
        SqlType[] numeric = [SqlType.TinyInt, SqlType.SmallInt, SqlType.Integer, SqlType.BigInt, SqlType.Real, SqlType.Double, SqlType.Numeric];

        // Act and assert
        foreach (string name in new[] { "UPPER", "LOWER", "LENGTH", "CHAR_LENGTH", "CHARACTER_LENGTH", "POSITION", "STRPOS", "ABS" })
        {
            var functions = catalog.GetOverloads(name);
            if (name == "ABS")
            {
                functions.Select(f => f.Parameters.Single()).ShouldBe(numeric);
            }
            else
            {
                SqlType[] parameters = name is "POSITION" or "STRPOS" ? [SqlType.Text, SqlType.Text] : [SqlType.Text];
                functions.ShouldHaveSingleItem().Parameters.ShouldBe(parameters);
            }
            foreach (var function in functions)
            {
                function.ShouldBeOfType<SqlBuiltinScalarFunction>();
                function.ResultRule.ShouldBe(SqlResultRule.Declared);
                function.ReturnType.ShouldBe(name is "UPPER" or "LOWER" or "ABS" ? function.Parameters[0] : SqlType.Integer);
                function.Volatility.ShouldBe(SqlFunctionVolatility.Immutable);
                function.NullBehavior.ShouldBe(SqlNullBehavior.ReturnsNullOnNullInput);
            }
        }
    }

    // PostgreSQL 16 returned the column type and ordered values or a SQLSTATE. The
    // parameterized CHAR_LENGTH, CHARACTER_LENGTH, POSITION and STRPOS rows are derived
    // from the recorded LENGTH rows and the PostgreSQL 16 signatures.
    // @p represents $1 with the corresponding input type, untyped for NULL.
    [Fact(DisplayName = "Cohesion Test [Sql] - Scalar signatures match PostgreSQL values, types and diagnostics with explicit dialect differences")]
    public async Task Execute_ScalarStatements_ShouldMatchRecordedAnswers()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("scalar-catalog", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        var lines = File.ReadAllLines(FixturePath());
        lines.Length.ShouldBe(774);
        int differences = 0;

        // Act and assert in order. DDL establishes the inputs for subsequent reads and writes.
        foreach (string line in lines.Skip(1))
        {
            var fields = line.Split('\t');
            string actual = await ExecuteAsync(session, fields[0], fields[1]);
            string reference = fields[2] switch
            {
                "42883" => "CS01006",
                "42601" => "CS00003",
                "22003" => "CS02002",
                "23514" => "CS03038",
                "42704" => "CS02010",
                "22P02" => "CS02022",
                _ => fields[2],
            };
            if (fields[3] == "-") { actual.ShouldBe(reference, line); }
            else
            {
                differences++;
                actual.ShouldBe(fields[3], line);
                actual.ShouldNotBe(reference, line);
            }
        }
        // The reference server lacked PostGIS. The two spatial types now bind,
        // so each of the eight nonspatial signatures fails at overload resolution.
        differences.ShouldBe(78);
    }

    private sealed class NiladicFunction : SqlScalarFunction
    {
        internal NiladicFunction(string name) : base(name, [], SqlType.Integer) { }

        protected override SqlValue InvokeCore(scoped in SqlArguments arguments) => SqlValue.FromInt32(1);
    }

    private static string FixturePath([CallerFilePath] string file = "")
        => Path.Combine(Path.GetDirectoryName(file)!, "TestObjects", "ScalarFunctionsPostgres16.tsv");

    private static async Task<string> ExecuteAsync(SqlDatabaseSession session, string sql, string parameter)
    {
        var parameters = parameter.Length == 0 ? null : new Dictionary<string, object?>
        {
            ["p"] = parameter switch
            {
                "text" => "Abc",
                "number" => -7,
                "null" => null,
                "flag" => true,
                "real" => -2.5f,
                "small" => (short)-3,
                "big" => -4L,
                "decimal" => -1.25m,
                "double" => -4.125d,
                _ => throw new InvalidDataException(parameter),
            },
        };

        try
        {
            if (await session.ExecuteAsync(sql, parameters, CancellationToken.None) is not DatabaseResultSet result) { return "OK"; }
            await using (result)
            {
                var type = result.Columns.Single().Type;
                var values = new List<string>();
                await foreach (var row in result.GetRowsAsync(CancellationToken.None))
                {
                    object? value = row.GetValue(0);
                    if (value is not null) { SqlValue.FromObject(value).Type.ShouldBe(type, sql); }
                    values.Add(value is null ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture)!);
                }
                return type + "=" + (values.Count == 0 ? "(empty)" : string.Join(',', values));
            }
        }
        catch (DatabaseException exception) when (exception.Diagnostics.Count > 0)
        {
            return exception.Diagnostics[0].Code!;
        }
    }
}
