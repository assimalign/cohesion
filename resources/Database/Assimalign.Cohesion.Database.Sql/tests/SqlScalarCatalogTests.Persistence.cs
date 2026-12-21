using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Schema;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlScalarCatalogTests
{
    // Supply a different catalog only to the writer. Reopen through the production
    // entry point so the reader must honor the identities and output types on disk.
    internal static SqlDatabaseEngine CreateWriter(string root, SqlFunction function)
    {
        var catalog = new SqlFunctionCatalog(SqlFunctionCatalog.Standard.Where(candidate =>
            !candidate.Name.Equals(function.Name, StringComparison.OrdinalIgnoreCase)).Append(function));
        var writer = SqlDatabaseEngine.CreateUncomposed("scalar-writer", new() { RootPath = root }, catalog);
        writer.Compose([], []);
        writer.CompleteProvisioningBuild();
        return writer;
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A view enforces its recorded input signature and output type after reopen")]
    [InlineData("ABS(n)")]
    [InlineData("LENGTH(s)")]
    [InlineData("CHAR_LENGTH(s)")]
    [InlineData("CHARACTER_LENGTH(s)")]
    [InlineData("POSITION('b' IN s)")]
    [InlineData("STRPOS(s, 'b')")]
    public async Task Open_IncompatibleView_ShouldRejectRead(string expression)
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            // Arrange
            SqlFunction function = expression == "ABS(n)" ? new PolymorphicMagnitude()
                : new BigIntResult(expression[..expression.IndexOf('(')]);
            await using (var writer = CreateWriter(root, function))
            {
                await using var session = await (await writer.CreateDatabaseAsync("db")).CreateSessionAsync();
                await session.ExecuteAsync("CREATE TABLE t(n INT, s TEXT)");
                await session.ExecuteAsync("INSERT INTO t VALUES (-2,'ab')");
                await session.ExecuteAsync($"CREATE VIEW v AS SELECT {expression} AS result FROM t");
                (await ExecuteAsync(session, "SELECT result FROM v", "")).ShouldBe("Int64=2");
            }

            // Act and assert
            await using var reader = SqlDatabaseEngine.Create("scalar-reader", new() { RootPath = root });
            await using var reopened = await (await reader.OpenDatabaseAsync("db")).CreateSessionAsync();
            (await ExecuteAsync(reopened, "SELECT result FROM v", "")).ShouldBe("CS01009");
            (await ExecuteAsync(reopened, $"SELECT {expression} FROM t", "")).ShouldBe("Int32=2");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Text measurements rebind in checks, defaults, generated columns and partial indexes")]
    [InlineData("CHAR_LENGTH", "CHAR_LENGTH(s)", "CHAR_LENGTH('😀b')")]
    [InlineData("CHARACTER_LENGTH", "CHARACTER_LENGTH(s)", "CHARACTER_LENGTH('😀b')")]
    [InlineData("POSITION", "POSITION('b' IN s)", "POSITION('b' IN '😀b')")]
    [InlineData("STRPOS", "STRPOS(s, 'b')", "STRPOS('😀b', 'b')")]
    public async Task Open_NarrowerTextResult_ShouldPreserveColumnTypesAndEnforcement(string name, string expression, string defaultExpression)
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            // Arrange
            await using (var writer = CreateWriter(root, new BigIntResult(name)))
            {
                await using var session = await (await writer.CreateDatabaseAsync("db")).CreateSessionAsync();
                await session.ExecuteAsync($"""
                    CREATE TABLE t(n INT, s TEXT, d BIGINT DEFAULT {defaultExpression},
                        g BIGINT GENERATED ALWAYS AS ({expression}) STORED, CHECK ({expression} > 0))
                    """);
                await session.ExecuteAsync($"CREATE UNIQUE INDEX ix ON t(n) WHERE {expression} > 1");
                await session.ExecuteAsync($"CREATE VIEW v AS SELECT CAST({expression} AS BIGINT) AS result FROM t");
                await session.ExecuteAsync("INSERT INTO t(n,s) VALUES (1,'😀b')");
                (await ExecuteAsync(session, $"SELECT {expression} FROM t", "")).ShouldBe("Int64=2");
            }

            // Act
            await using var reader = SqlDatabaseEngine.Create("scalar-reader", new() { RootPath = root });
            await using var reopened = await (await reader.OpenDatabaseAsync("db")).CreateSessionAsync();
            await reopened.ExecuteAsync("INSERT INTO t(n,s) VALUES (1,'b')");

            // Assert
            (await ExecuteAsync(reopened, $"SELECT {expression} FROM t ORDER BY g", "")).ShouldBe("Int32=1,2");
            (await ExecuteAsync(reopened, "SELECT result FROM v ORDER BY result", "")).ShouldBe("Int64=1,2");
            (await ExecuteAsync(reopened, "SELECT g FROM t ORDER BY g", "")).ShouldBe("Int64=1,2");
            (await ExecuteAsync(reopened, "SELECT d FROM t ORDER BY g", "")).ShouldBe("Int64=2,2");
            (await ExecuteAsync(reopened, "INSERT INTO t(n,s) VALUES (2,'')", "")).ShouldBe("CS03038");
            (await ExecuteAsync(reopened, "INSERT INTO t(n,s) VALUES (1,'ab')", "")).ShouldBe("CS03037");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A compiled CHECK keeps its text signature when the result narrows")]
    public async Task Build_NarrowerTextResult_ShouldReuseCompiledCheck()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            // Arrange
            var schema = SqlSchema.Create("db", builder => builder.Table<Measurement>("t", table =>
            {
                table.Key(row => row.N);
                table.Column(row => row.S, "TEXT");
                table.Check("ck", "CHAR_LENGTH(S) < 3");
            }));
            await using (var writer = CreateWriter(root, new BigIntResult("CHAR_LENGTH")))
            {
                var database = await writer.CreateDatabaseAsync("db");
                await database.ApplySchemaAsync(schema.Compile());
            }

            // Act
            var builder = SqlDatabaseEngine.CreateBuilder("scalar-reader");
            builder.Options.RootPath = root;
            builder.AddDatabase(schema);
            await using var reader = await builder.BuildAsync();
            var reopened = await reader.OpenDatabaseAsync("db");

            // Assert
            var applied = reader.FindDeclaration(reopened.Name).ShouldNotBeNull().Result.ShouldNotBeNull();
            applied.WasAlreadyApplied.ShouldBeTrue();
            applied.OperationCount.ShouldBe(0);
            await using var session = await reopened.CreateSessionAsync();
            await session.ExecuteAsync("INSERT INTO t(N,S) VALUES (1,'😀b')");
            (await ExecuteAsync(session, "INSERT INTO t(N,S) VALUES (2,'😀bc')", "")).ShouldBe("CS03038");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - An unavailable ABS signature permits reads and refuses dependent writes")]
    [InlineData("CREATE TABLE t(n INT, CHECK (ABS(n) < 5))")]
    [InlineData("CREATE TABLE t(n INT, d BIGINT DEFAULT ABS(1))")]
    [InlineData("CREATE INDEX ix ON t(n) WHERE ABS(n) < 5")]
    public async Task Open_MissingMagnitudeSignature_ShouldProtectWrites(string statement)
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            // Arrange
            await using (var writer = CreateWriter(root, new PolymorphicMagnitude()))
            {
                await using var session = await (await writer.CreateDatabaseAsync("db")).CreateSessionAsync();
                if (statement.StartsWith("CREATE INDEX", StringComparison.Ordinal)) { await session.ExecuteAsync("CREATE TABLE t(n INT)"); }
                await session.ExecuteAsync(statement);
                await session.ExecuteAsync("INSERT INTO t(n) VALUES (1)");
            }

            // Act and assert
            await using var reader = SqlDatabaseEngine.Create("scalar-reader", new() { RootPath = root });
            await using var reopened = await (await reader.OpenDatabaseAsync("db")).CreateSessionAsync();
            (await ExecuteAsync(reopened, "INSERT INTO t(n) VALUES (2)", "")).ShouldBe("CS01009");
            (await ExecuteAsync(reopened, "SELECT n FROM t", "")).ShouldBe("Int32=1");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - An unavailable generation signature refuses computation for either generation kind")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Open_MissingGenerationSignature_ShouldRefuseComputation(bool isVirtual)
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            // Arrange
            await using (var writer = CreateWriter(root, new PolymorphicMagnitude()))
            {
                var database = await writer.CreateDatabaseAsync("db");
                if (isVirtual)
                {
                    // Virtual DDL only allows native functions. Write the recorded
                    // identity directly because the fixture function is application code.
                    var generation = new SqlStoredGeneration("ABS(n)", [SqlDefinitionBinder.Key(new PolymorphicMagnitude())], true);
                    await database.Catalog.CreateTableAsync("dbo", "t",
                        [new("n", SqlType.Integer.Storage), new("g", SqlType.BigInt.Storage) { Generation = generation }]);
                }
                else
                {
                    await using var original = await database.CreateSessionAsync();
                    await original.ExecuteAsync("CREATE TABLE t(n INT, g BIGINT GENERATED ALWAYS AS (ABS(n)) STORED)");
                    await original.ExecuteAsync("INSERT INTO t(n) VALUES (-2)");
                    (await ExecuteAsync(original, "SELECT g FROM t", "")).ShouldBe("Int64=2");
                }
            }

            // Act
            await using var reader = SqlDatabaseEngine.Create("scalar-reader", new() { RootPath = root });
            await using var session = await (await reader.OpenDatabaseAsync("db")).CreateSessionAsync();
            if (isVirtual) { await session.ExecuteAsync("INSERT INTO t(n) VALUES(-2)"); }
            var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            {
                if (isVirtual)
                {
                    await using var result = (await session.ExecuteAsync("SELECT g FROM t")).ShouldBeAssignableTo<DatabaseResultSet>();
                    await SqlT1ScalarTests.ReadAsync(result);
                }
                else { await session.ExecuteAsync("INSERT INTO t(n) VALUES(-3)"); }
            });

            // Assert
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS01009");
            failure.InnerException.ShouldBeAssignableTo<DatabaseException>().ShouldNotBeNull().Diagnostics.ShouldContain(d => d.Code == "CS03087");
            failure.Message.ShouldContain("Generated column 'g'", Case.Sensitive);
            failure.Message.ShouldContain("ABS");
            failure.Message.ShouldContain("SQLSTATE 42883");
            failure.Message.ShouldContain("DROP COLUMN");
            failure.Message.ShouldNotContain("backup");
            (await ExecuteAsync(session, "SELECT n FROM t", "")).ShouldBe("Int32=-2");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A compiled CHECK binds the stored function identity on reopen")]
    public async Task Build_MissingCompiledCheckSignature_ShouldRefuseDeclaration()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            // Arrange
            var schema = SqlSchema.Create("db", builder => builder.Table<Measurement>("t", table =>
            {
                table.Key(row => row.N);
                table.Check("ck", "ABS(N) < 5");
            }));
            await using (var writer = CreateWriter(root, new PolymorphicMagnitude()))
            {
                var database = await writer.CreateDatabaseAsync("db");
                await database.ApplySchemaAsync(schema.Compile());
            }

            // Act
            var builder = SqlDatabaseEngine.CreateBuilder("scalar-reader");
            builder.Options.RootPath = root;
            builder.AddDatabase(schema);
            var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await builder.BuildAsync());

            // Assert
            failure.Diagnostics.ShouldContain(d => d.Code == "CS01009");
            failure.Message.ShouldContain("ABS(\"ANYELEMENT\")", Case.Sensitive);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Concrete scalar signatures survive file reopen and preserve enforcement")]
    public async Task Open_ConcreteSignatures_ShouldPreserveContracts()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            // Arrange
            await using (var writer = SqlDatabaseEngine.Create("scalar-writer", new() { RootPath = root }))
            {
                await using var session = await (await writer.CreateDatabaseAsync("db")).CreateSessionAsync();
                await session.ExecuteAsync("""
                    CREATE TABLE t(n INT, s TEXT, a INT GENERATED ALWAYS AS (ABS(n)) STORED,
                        l INT GENERATED ALWAYS AS (LENGTH(s)) VIRTUAL,
                        c BIGINT GENERATED ALWAYS AS (CHARACTER_LENGTH(s)) VIRTUAL,
                        CHECK (ABS(n) < 9 AND LENGTH(s) > 0))
                    """);
                await session.ExecuteAsync("CREATE UNIQUE INDEX ix ON t(n) WHERE LENGTH(LOWER(s)) > 0 AND ABS(n) > 0");
                await session.ExecuteAsync("""
                    CREATE VIEW v AS SELECT ABS(n) AS magnitude, LENGTH(UPPER(s)) AS size,
                        CHAR_LENGTH(s) AS characters, POSITION('a' IN s) AS pos FROM t
                    """);
                await session.ExecuteAsync("INSERT INTO t(n,s) VALUES (-3,'😀a')");
            }

            // Act and assert
            await using var reader = SqlDatabaseEngine.Create("scalar-reader", new() { RootPath = root });
            await using var reopened = await (await reader.OpenDatabaseAsync("db")).CreateSessionAsync();
            (await ExecuteAsync(reopened, "SELECT magnitude FROM v", "")).ShouldBe("Int32=3");
            (await ExecuteAsync(reopened, "SELECT size FROM v", "")).ShouldBe("Int32=2");
            (await ExecuteAsync(reopened, "SELECT characters FROM v", "")).ShouldBe("Int32=2");
            (await ExecuteAsync(reopened, "SELECT pos FROM v", "")).ShouldBe("Int32=2");
            (await ExecuteAsync(reopened, "INSERT INTO t(n,s) VALUES (9,'x')", "")).ShouldBe("CS03038");
            await SqlConstraintAssertions.ThrowAsync(async () => await reopened.ExecuteAsync("INSERT INTO t(n,s) VALUES (-3,'x')"));
            await reopened.ExecuteAsync("INSERT INTO t(n,s) VALUES (-1,'b')");
            (await ExecuteAsync(reopened, "SELECT a FROM t ORDER BY n", "")).ShouldBe("Int32=3,1");
            (await ExecuteAsync(reopened, "SELECT l FROM t ORDER BY n", "")).ShouldBe("Int32=2,1");
            (await ExecuteAsync(reopened, "SELECT c FROM t ORDER BY n", "")).ShouldBe("Int64=2,1");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class Measurement
    {
        public int N { get; set; }
        public string? S { get; set; }
    }

    // Preserve the built-in's inputs and Unicode behavior while writing a BIGINT result.
    private sealed class BigIntResult : SqlScalarFunction
    {
        private readonly SqlScalarFunction _function;

        internal BigIntResult(string name)
            : this((SqlScalarFunction)SqlFunctionCatalog.Standard.GetOverloads(name).Single()) { }

        private BigIntResult(SqlScalarFunction function)
            : base(function.Name, function.ParameterTypes, SqlType.BigInt, function.Volatility)
        {
            _function = function;
        }

        protected override SqlValue InvokeCore(scoped in SqlArguments arguments)
            => SqlValue.FromInt64(_function.Invoke(in arguments).AsInt32());
    }

    private sealed class PolymorphicMagnitude : SqlScalarFunction
    {
        internal PolymorphicMagnitude() : base("ABS", [SqlType.AnyElement], SqlType.BigInt, SqlFunctionVolatility.Immutable) { }

        protected override SqlValue InvokeCore(scoped in SqlArguments arguments)
            => SqlValue.FromInt64(Math.Abs((long)arguments.GetInt32(0)));
    }
}
