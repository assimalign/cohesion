using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Phase E2 part 2: what a stored or declared definition does with the engine's functions. A
/// compiled schema's <c>table.Check(name, sql)</c> binds to the frozen catalog in the build's phase 3,
/// before any file is touched (owner decision 64); a stored CHECK that calls a function the opening
/// engine does not register opens, keeps its reads and fails each write with <c>CS01009</c>, and
/// fails the build of an engine that declares its database (decision 65); and
/// <c>COHESION_SCHEMA.FUNCTIONS</c> lists the catalog and the special forms (decision 66).
/// </summary>
public sealed partial class SqlFunctionExtensibilityTests
{
    private const string unregisteredFunction = "CS01009";

    /// <summary>
    /// A stored CHECK whose function the opening engine does not resolve binds as unresolved (owner
    /// decision 65): the database opens and its reads proceed; a write that would evaluate the CHECK
    /// fails with <c>CS01009</c> naming the function, the table and the constraint, on a session
    /// that stays usable; a DELETE, an unrelated DROP COLUMN and the constraint's own DROP still run,
    /// after which the table accepts writes again.
    /// </summary>
    /// <param name="registration">How the reopening engine registers <c>is_email</c>.</param>
    /// <param name="reason">The reason the failure gives.</param>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Functions: a stored CHECK over a function the engine no longer registers opens and refuses writes with CS01009")]
    [InlineData("none", "which this engine does not register")]
    [InlineData("aggregate", "which this engine registers as an aggregate")]
    [InlineData("other-signature",
        "which no overload this engine registers accepts (CS01006: Function 'is_email' has no overload that accepts argument types (TEXT). " +
        "Accepted: is_email(BIGINT).)")]
    public async Task Open_StoredCheckOverUnregisteredFunction_ShouldOpenReadAndRefuseWrites(string registration, string reason)
    {
        string root = NewRoot();
        try
        {
            // Arrange
            await SeedCustomersAsync(root);
            await using var reopened = await BuildAsync(functions =>
            {
                switch (registration)
                {
                    case "aggregate":
                        functions.Add(SqlAggregateFunction.Create<long, string, long>("is_email",
                            static () => 0L, static (long count, string _) => count + 1, static (long count) => count));
                        break;
                    case "other-signature":
                        functions.Add(SqlScalarFunction.Create("is_email", static (long value) => value > 0, SqlFunctionVolatility.Immutable));
                        break;
                }
            }, root);

            // Act
            var shop = await reopened.OpenDatabaseAsync("shop");
            await using var session = await shop.CreateSessionAsync(CancellationToken.None);
            var rows = await RowsAsync(session, "SELECT id, email FROM customers ORDER BY id");
            var insert = await Should.ThrowAsync<DatabaseException>(() =>
                ExecuteAsync(session, "INSERT INTO customers (id, email, note) VALUES (2, 'bob@example.com', 'n')"));
            var update = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, "UPDATE customers SET note = 'x'"));
            await ExecuteAsync(session, "ALTER TABLE customers DROP COLUMN note");
            await ExecuteAsync(session, "DELETE FROM customers WHERE id = 1");
            await ExecuteAsync(session, "ALTER TABLE customers DROP CONSTRAINT ck_email");
            await ExecuteAsync(session, "INSERT INTO customers (id, email) VALUES (3, 'nobody')");

            // Assert
            string expected = $"{unregisteredFunction}: CHECK constraint 'ck_email' on table 'dbo.customers' calls function 'is_email(TEXT)', " +
                $"{reason}. " + CheckRepair("is_email(email)");
            rows.ShouldBe([[1L, "ann@example.com"]]);
            insert.ShouldHaveMessage(expected);
            update.ShouldHaveMessage(expected);
            (await RowsAsync(session, "SELECT id, email FROM customers")).ShouldBe([[3L, "nobody"]]);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    /// <summary>
    /// An application that keeps a registered function's name and parameters but changes its result
    /// type changed its code, not the catalog (owner decision 65): a stored CHECK whose call no longer
    /// fits (a BOOLEAN predicate, a comparison) opens and serves reads, each write that would evaluate
    /// it fails with <c>CS01009</c> naming the call and what it now returns, dropping the CHECK
    /// restores writes, and an engine that declares the database fails its build with the same code.
    /// </summary>
    /// <param name="change">How the reopening engine registers the function.</param>
    /// <param name="check">The stored predicate.</param>
    /// <param name="signature">The call as the failure names it.</param>
    /// <param name="reason">The reason the failure gives.</param>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Functions: a stored CHECK over a function whose result type changed opens and refuses writes with CS01009")]
    [InlineData("text", "is_email(email)", "is_email(TEXT)", "which this engine registers returning TEXT, where the CHECK needs BOOLEAN")]
    [InlineData("anyelement", "is_email(email)", "is_email(TEXT)", "whose recorded identity 'IS_EMAIL(TEXT)' this engine does not register")]
    [InlineData("score-text", "score(email) < 100", "score(TEXT)",
        "which this engine registers returning TEXT, where the CHECK needs a value that compares with INTEGER")]
    public async Task Open_StoredCheckWhoseFunctionChangedItsResult_ShouldOpenAndRefuseWrites(string change, string check, string signature, string reason)
    {
        string root = NewRoot();
        try
        {
            // Arrange: written by an engine whose is_email returns BOOLEAN and whose score returns BIGINT.
            await SeedAsync(root, functions => functions
                .Add(SqlScalarFunction.Create("is_email", static (string value) => value.Contains('@'), SqlFunctionVolatility.Immutable))
                .Add(SqlScalarFunction.Create("score", static (string value) => (long)value.Length, SqlFunctionVolatility.Immutable)),
                $"CREATE TABLE customers (id BIGINT, email TEXT, CONSTRAINT ck_email CHECK ({check}))");
            Action<SqlFunctionCollection> changed = change switch
            {
                "text" => static functions => functions.Add(SqlScalarFunction.Create("is_email", static (string value) => value, SqlFunctionVolatility.Immutable)),
                "anyelement" => static functions => functions.Add(new ElementIsEmailFunction()),
                _ => static functions => functions.Add(SqlScalarFunction.Create("score", static (string value) => value, SqlFunctionVolatility.Immutable)),
            };
            await using var reopened = await BuildAsync(changed, root);

            // Act
            var shop = await reopened.OpenDatabaseAsync("shop");
            await using var session = await shop.CreateSessionAsync(CancellationToken.None);
            var rows = await RowsAsync(session, "SELECT id, email FROM customers");
            var insert = await Should.ThrowAsync<DatabaseException>(() =>
                ExecuteAsync(session, "INSERT INTO customers (id, email) VALUES (2, 'bob@example.com')"));
            await ExecuteAsync(session, "ALTER TABLE customers DROP CONSTRAINT ck_email");
            await ExecuteAsync(session, "INSERT INTO customers (id, email) VALUES (3, 'nobody')");

            // Assert
            rows.ShouldBe([[1L, "ann@example.com"]]);
            insert.ShouldHaveMessage(
                $"{unregisteredFunction}: CHECK constraint 'ck_email' on table 'dbo.customers' calls function '{signature}', {reason}. " +
                CheckRepair(check));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    /// <summary>
    /// A declaring build verifies stored definitions whose function changed its result as it verifies
    /// missing ones (step 6, owner decision 65): the build fails with <c>CS01009</c> and the engine
    /// is disposed.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Functions: a declaring build fails with CS01009 when a stored CHECK's function changed its result")]
    public async Task Build_DeclaredDatabaseWhoseCheckFunctionChangedItsResult_ShouldFailWithCS01009()
    {
        string root = NewRoot();
        try
        {
            // Arrange
            await SeedCustomersAsync(root);
            var builder = SqlDatabaseEngine.CreateBuilder("sql-functions");
            builder.Options.RootPath = root;
            builder.Functions.Add(SqlScalarFunction.Create("is_email", static (string value) => value, SqlFunctionVolatility.Immutable));
            builder.AddDatabase("shop");

            // Act
            var failure = await Should.ThrowAsync<DatabaseException>(async () => await builder.BuildAsync());

            // Assert
            failure.ShouldStartWithMessage(
                $"{unregisteredFunction}: SQL engine 'sql-functions', database 'shop': CHECK constraint 'ck_email' on table 'dbo.customers' " +
                "calls function 'is_email(TEXT)', which this engine registers returning TEXT, where the CHECK needs BOOLEAN.", Case.Sensitive);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    /// <summary>
    /// A missing stored overload leaves the table readable. Each write evaluating
    /// the CHECK fails with <c>CS01009</c>, even when a built-in shares the name.
    /// </summary>
    /// <param name="stored">How the CHECK was stored: by DDL over the overload, or straight into the catalog.</param>
    /// <param name="predicate">The stored predicate.</param>
    /// <param name="signature">The call as the failure names it.</param>
    /// <param name="mismatch">The arity failure the reason quotes.</param>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Functions: a stored call of a standard-library name no built-in takes opens and refuses writes with CS01009")]
    [InlineData("ddl", "upper(email, 2) <> ''", "upper(TEXT, INTEGER)",
        "CS01006: Function 'upper' takes exactly 1 argument but was called with 2. Accepted: UPPER(TEXT).")]
    [InlineData("catalog", "ABS(id, 1) > 0", "ABS(BIGINT, INTEGER)",
        "CS01006: Function 'ABS' takes exactly 1 argument but was called with 2. Accepted: ABS(TINYINT) or ABS(SMALLINT) or ABS(INTEGER) or ABS(BIGINT) or ABS(REAL) or ABS(DOUBLE) or ABS(NUMERIC).")]
    [InlineData("catalog", "id > 0 AND UPPER(email, email) IS NOT NULL", "UPPER(TEXT, TEXT)",
        "CS01006: Function 'UPPER' takes exactly 1 argument but was called with 2. Accepted: UPPER(TEXT).")]
    public async Task Open_StoredStandardNameCallNoBuiltInTakes_ShouldOpenAndRefuseWrites(string stored, string predicate, string signature, string mismatch)
    {
        string root = NewRoot();
        try
        {
            // Arrange
            var overload = SqlScalarFunction.Create("upper", static (string text, long times) => string.Concat(Enumerable.Repeat(text, (int)times)),
                SqlFunctionVolatility.Immutable);
            await using (var engine = SqlScalarCatalogTests.CreateWriter(root, overload))
            {
                var shop = await engine.CreateDatabaseAsync("shop");
                await using var session = await shop.CreateSessionAsync(CancellationToken.None);
                string constraint = stored == "ddl" ? predicate : "id > 0";
                await ExecuteAsync(session, $"CREATE TABLE customers (id BIGINT, email TEXT, CONSTRAINT ck_email CHECK ({constraint}))");
                await ExecuteAsync(session, "INSERT INTO customers (id, email) VALUES (1, 'ann@example.com')");
                if (stored == "catalog")
                {
                    shop.Catalog.TryGetTable("dbo", "customers", out var table).ShouldBeTrue();
                    var replaced = new SqlCatalogTable(table.ObjectId, table.Schema, table.Name, table.Columns.ToArray(), table.PrimaryKeyColumns,
                        table.Owner, table.OwningSchema,
                        [new SqlCatalogConstraint("ck_email", SqlCatalogConstraintKind.Check, [], checkExpression: predicate,
                            checkFunctionCalls: [predicate.StartsWith("ABS", StringComparison.Ordinal)
                                ? "F:" + SqlDefinitionBinder.Signature("ABS", [SqlType.BigInt, SqlType.Integer])
                                : "F:" + SqlDefinitionBinder.Signature("UPPER", [SqlType.Text, SqlType.Text])])]);
                    await shop.Catalog.PublishTableAsync(replaced, [], shop.Catalog.GetIndexRegistrations(), replaceExisting: true);
                }
            }

            await using var reopened = await BuildAsync(static _ => { }, root);

            // Act
            var reopenedShop = await reopened.OpenDatabaseAsync("shop");
            await using var reader = await reopenedShop.CreateSessionAsync(CancellationToken.None);
            var rows = await RowsAsync(reader, "SELECT id FROM customers");
            var insert = await Should.ThrowAsync<DatabaseException>(() =>
                ExecuteAsync(reader, "INSERT INTO customers (id, email) VALUES (2, 'bob@example.com')"));

            // Assert
            rows.ShouldBe([[1L]]);
            insert.ShouldHaveMessage(
                $"{unregisteredFunction}: CHECK constraint 'ck_email' on table 'dbo.customers' calls function '{signature}', which no overload " +
                $"this engine registers accepts ({mismatch}). " + CheckRepair(predicate));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    /// <summary>
    /// DDL refuses a CHECK in which an application function's result cannot be used where the
    /// predicate uses it, which the evaluator would refuse on every row: compared with a value of a
    /// type it does not compare with, or used as a number.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Functions: DDL refuses a CHECK whose application function result does not fit its position")]
    public async Task CreateTable_CheckWhoseFunctionResultDoesNotFit_ShouldBeRefused()
    {
        // Arrange
        await using var engine = await BuildAsync(RegisterIsEmail);
        await using var session = await SessionAsync(engine);

        // Act
        var compared = await Should.ThrowAsync<DatabaseException>(() =>
            ExecuteAsync(session, "CREATE TABLE c (email TEXT, CONSTRAINT ck CHECK (is_email(email) = 'yes'))"));
        var arithmetic = await Should.ThrowAsync<DatabaseException>(() =>
            ExecuteAsync(session, "CREATE TABLE c (email TEXT, n BIGINT, CONSTRAINT ck CHECK (n - is_email(email) > 0))"));
        var between = await Should.ThrowAsync<DatabaseException>(() =>
            ExecuteAsync(session, "CREATE TABLE c (email TEXT, CONSTRAINT ck CHECK (is_email(email) BETWEEN 1 AND 2))"));
        await ExecuteAsync(session, "CREATE TABLE c (email TEXT, CONSTRAINT ck CHECK (is_email(email) = TRUE AND UPPER(email) <> ''))");

        // Assert
        compared.Message.ShouldBe("Function 'is_email' returns BOOLEAN, where the CHECK needs a value that compares with TEXT.");
        arithmetic.Message.ShouldBe("Function 'is_email' returns BOOLEAN, where the CHECK needs a number.");
        between.Message.ShouldBe("Function 'is_email' returns BOOLEAN, where the CHECK needs a value that compares with INTEGER.");
    }

    /// <summary>
    /// An engine that declares the database verifies its stored definitions after provisioning
    /// (step 6, owner decision 65): one that calls a function the engine does not register fails the
    /// build with <c>CS01009</c>, naming the engine, the database, the table, the constraint and
    /// the function, and the engine is disposed; nothing was damaged, so a build that registers the
    /// function again succeeds.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Functions: an engine that declares a database whose stored CHECK it cannot resolve fails its build with CS01009")]
    public async Task Build_DeclaredDatabaseWithUnresolvedStoredCheck_ShouldFailWithCS01009()
    {
        string root = NewRoot();
        try
        {
            // Arrange
            await SeedCustomersAsync(root);
            SqlDatabaseEngine? product = null;
            var builder = SqlDatabaseEngine.CreateBuilder("sql-functions");
            builder.Options.RootPath = root;
            builder.AddWorker(engine => new RecordingWorker(product = engine));
            builder.AddDatabase("shop");

            // Act
            var failure = await Should.ThrowAsync<DatabaseException>(async () => await builder.BuildAsync());
            await using var repaired = await BuildAsync(RegisterIsEmail, root, declare: "shop");

            // Assert
            failure.ShouldHaveMessage(
                $"{unregisteredFunction}: SQL engine 'sql-functions', database 'shop': CHECK constraint 'ck_email' on table 'dbo.customers' " +
                "calls function 'is_email(TEXT)', which this engine does not register. " + CheckRepair("is_email(email)") +
                " Repair the definition through an engine that does not declare the database.");
            failure.InnerException.ShouldNotBeNull().ShouldStartWithMessage($"{unregisteredFunction}: CHECK constraint 'ck_email'", Case.Sensitive);
            product.ShouldNotBeNull().State.ShouldBe(EngineState.Disposed);
            repaired.TryGetDatabase("shop", out SqlDatabase? shop).ShouldBeTrue();
            await using var session = await shop!.CreateSessionAsync(CancellationToken.None);
            await SqlConstraintAssertions.ThrowAsync(() =>
                ExecuteAsync(session, "INSERT INTO customers (id, email) VALUES (2, 'nobody')"));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    /// <summary>
    /// <c>COHESION_SCHEMA.FUNCTIONS</c> lists every function of the engine's catalog, one row per
    /// overload in registration order with its kind, parameter and return types, volatility (NULL for
    /// an aggregate, which is never folded or admitted in a CHECK), NULL behavior and origin, then the
    /// special forms (owner decision 66); it is read-only.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Functions: COHESION_SCHEMA.FUNCTIONS lists the catalog and the special forms")]
    public async Task Query_FunctionsView_ShouldListTheCatalogAndTheSpecialForms()
    {
        // Arrange
        await using var engine = await BuildAsync(functions => functions
            .Add(new ClampFunction())
            .Add(new NullCheckFunction())
            .Add(new MedianFunction()));
        await using var session = await SessionAsync(engine);

        // Act
        var rows = await RowsAsync(session, "SELECT * FROM COHESION_SCHEMA.FUNCTIONS");
        var registered = await RowsAsync(session, "SELECT FUNCTION_NAME FROM COHESION_SCHEMA.FUNCTIONS WHERE IS_BUILT_IN = 'NO' ORDER BY FUNCTION_NAME");
        var readOnly = await Should.ThrowAsync<DatabaseException>(() =>
            ExecuteAsync(session, "INSERT INTO COHESION_SCHEMA.FUNCTIONS (FUNCTION_NAME) VALUES ('x')"));

        // Assert
        string[] specialForms = ["COALESCE", "NULLIF", "GREATEST", "LEAST", "GROUPING", "GROUPING_ID", "CASE", "CAST", "EXTRACT"];
        rows.Select(row => (string)row[0]!).ShouldBe(engine.Functions.Select(function => function.Name).Concat(specialForms));
        rows.Single(row => Equals(row[0], "UPPER")).ShouldBe(["UPPER", "SCALAR", "TEXT", 1L, "TEXT", "IMMUTABLE", "RETURNS NULL ON NULL INPUT", "YES", "NO", null, null]);
        rows.Single(row => Equals(row[0], "COUNT") && Equals(row[2], "*")).ShouldBe(["COUNT", "AGGREGATE", "*", 0L, "BIGINT", null, "RETURNS NULL ON NULL INPUT", "YES", "NO", null, null]);
        rows.Single(row => Equals(row[0], "COUNT") && Equals(row[2], "ANY")).ShouldBe(["COUNT", "AGGREGATE", "ANY", 1L, "BIGINT", null, "RETURNS NULL ON NULL INPUT", "YES", "NO", null, null]);
        foreach (string name in new[] { "SUM", "AVG" })
        {
            foreach (string input in new[] { "NUMERIC", "REAL", "DOUBLE" })
            {
                string output = name == "AVG" && input == "REAL" ? "DOUBLE" : input;
                rows.Single(row => Equals(row[0], name) && Equals(row[2], input)).ShouldBe(
                    [name, "AGGREGATE", input, 1L, output, null, "RETURNS NULL ON NULL INPUT", "YES", "NO", null, null]);
            }
        }
        rows.Single(row => Equals(row[0], "clamp")).ShouldBe(["clamp", "SCALAR", "BIGINT, BIGINT, BIGINT", 3L, "BIGINT", "IMMUTABLE", "RETURNS NULL ON NULL INPUT", "NO", "NO", null, null]);
        rows.Single(row => Equals(row[0], "is_missing")).ShouldBe(["is_missing", "SCALAR", "ANY", 1L, "BOOLEAN", "IMMUTABLE", "CALLED ON NULL INPUT", "NO", "NO", null, null]);
        rows.Single(row => Equals(row[0], "median")).ShouldBe(["median", "AGGREGATE", "DOUBLE", 1L, "DOUBLE", null, "RETURNS NULL ON NULL INPUT", "NO", "NO", null, null]);
        foreach (string form in specialForms)
        {
            rows.Single(row => Equals(row[0], form)).ShouldBe([form, "SPECIAL FORM", null, null, null, null, null, "YES", "NO", null, null]);
        }

        registered.ShouldBe([["clamp"], ["is_missing"], ["median"]]);
        readOnly.Message.ShouldBe("System view 'COHESION_SCHEMA.FUNCTIONS' is read-only.");
    }

    /// <summary>
    /// A sign over a constant binds as the constant it spells, as PostgreSQL's grammar reads <c>-5</c>,
    /// so an immutable call over it folds once (the design's Q6, <c>ABS(-5)</c>); a sign that fails
    /// over its constant is kept and fails only when a row reaches it, as before.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Functions: an immutable call over a signed constant folds once, and a failing sign still fails per row")]
    public async Task ExecuteAsync_CallOverSignedConstant_ShouldFoldOnce()
    {
        // Arrange
        var doubled = new CountingFunction("doubled", SqlFunctionVolatility.Immutable);
        await using var engine = await BuildAsync(functions => functions.Add(doubled));
        await using var session = await SessionAsync(engine);
        await ExecuteAsync(session, "CREATE TABLE t (id INT)");
        await ExecuteAsync(session, "INSERT INTO t VALUES (1), (2), (3)");
        await ExecuteAsync(session, "CREATE TABLE empty_rows (id INT)");

        // Act
        var folded = await RowsAsync(session, "SELECT doubled(-21), ABS(-5), -(-7) FROM t");
        var overEmpty = await RowsAsync(session, "SELECT -(-9223372036854775808) FROM empty_rows");
        var overflow = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, "SELECT -(-9223372036854775808) FROM t"));

        // Assert
        folded.ShouldBe([[-42L, 5, 7], [-42L, 5, 7], [-42L, 5, 7]]);
        doubled.Calls.ShouldBe(1);
        overEmpty.ShouldBeEmpty();
        overflow.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS02002");
    }

    private static string CheckRepair(string predicate)
        => $"The stored CHECK is {predicate} (SQLSTATE 42883). Register the function as it was on SqlDatabaseEngineBuilder.Functions. " +
            "Use ALTER TABLE \"dbo\".\"customers\" DROP CONSTRAINT \"ck_email\" to remove the constraint.";

    // A database 'shop' whose ad-hoc CHECK calls is_email, holding one row, written by an engine that
    // registers is_email and then closed.
    private static Task SeedCustomersAsync(string root)
        => SeedAsync(root, RegisterIsEmail,
            "CREATE TABLE customers (id BIGINT, email TEXT, note TEXT, CONSTRAINT ck_email CHECK (is_email(email)))");

    // A database 'shop' with one table created by the DDL, holding one customer, written by an engine
    // with the registrations and then closed.
    private static async Task SeedAsync(string root, Action<SqlFunctionCollection> register, string createTable)
    {
        await using var engine = await BuildAsync(register, root);
        var shop = await engine.CreateDatabaseAsync("shop");
        await using var session = await shop.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, createTable);
        await ExecuteAsync(session, "INSERT INTO customers (id, email) VALUES (1, 'ann@example.com')");
    }

    /// <summary><c>is_email(ANYELEMENT)</c> returning its argument: a polymorphic result where a BOOLEAN was stored.</summary>
    private sealed class ElementIsEmailFunction : SqlScalarFunction
    {
        public ElementIsEmailFunction()
            : base("is_email", [SqlType.AnyElement], SqlType.AnyElement, SqlFunctionVolatility.Immutable)
        {
        }

        protected override SqlValue InvokeCore(scoped in SqlArguments arguments) => arguments[0];
    }

    private static void RegisterIsEmail(SqlFunctionCollection functions)
        => functions
            .Add(SqlScalarFunction.Create("is_email", static (string value) => value.Contains('@'), SqlFunctionVolatility.Immutable))
            .Add(SqlScalarFunction.Create("is_email_volatile", static (string value) => value.Contains('@')));

    private static string NewRoot()
        => Path.Combine(Path.GetTempPath(), "cohesion-function-definitions", Guid.NewGuid().ToString("N"));

    private static void DeleteRoot(string root)
    {
        if (Directory.Exists(root))
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup.
            }
        }
    }
}
