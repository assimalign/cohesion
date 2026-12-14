using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Schema;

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
    /// A declared CHECK over a registered immutable function provisions as a schema-owned constraint,
    /// is enforced, and reopens: the next build over the same files binds it again and skips the
    /// applied schema.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Functions: a declared table.Check over a registered function provisions, enforces and reopens")]
    public async Task Build_DeclaredCheckOverRegisteredFunction_ShouldProvisionEnforceAndReopen()
    {
        string root = NewRoot();
        try
        {
            // Arrange
            await using (var first = await DeclaringBuilder(root, "is_email(Email) AND LENGTH(Email) < 100").BuildAsync())
            {
                first.TryGetDatabase("shop", out SqlDatabase? created).ShouldBeTrue();
                await using var session = await created!.CreateSessionAsync(CancellationToken.None);
                await ExecuteAsync(session, "INSERT INTO customers (Id, Email) VALUES (1, 'ann@example.com')");
                await SqlConstraintAssertions.ThrowAsync(() =>
                    ExecuteAsync(session, "INSERT INTO customers (Id, Email) VALUES (2, 'nobody')"));
            }

            // Act
            await using var second = await DeclaringBuilder(root, "is_email(Email) AND LENGTH(Email) < 100").BuildAsync();
            second.TryGetDatabase("shop", out SqlDatabase? shop).ShouldBeTrue();
            await using var again = await shop!.CreateSessionAsync(CancellationToken.None);
            var violation = await SqlConstraintAssertions.ThrowAsync(() =>
                ExecuteAsync(again, "INSERT INTO customers (Id, Email) VALUES (3, 'still-nobody')"));
            var volatileRefusal = await Should.ThrowAsync<DatabaseException>(() =>
                ExecuteAsync(again, "CREATE TABLE notes (body TEXT, CONSTRAINT ck CHECK (is_email_volatile(body)))"));
            await ExecuteAsync(again, "CREATE TABLE notes (body TEXT)");
            var volatileAddition = await Should.ThrowAsync<DatabaseException>(() =>
                ExecuteAsync(again, "ALTER TABLE notes ADD CONSTRAINT ck CHECK (is_email_volatile(body))"));

            // Assert
            violation.ShouldNotBeNull();
            second.DeclaredDatabases.ShouldHaveSingleItem().Result.ShouldNotBeNull().WasAlreadyApplied.ShouldBeTrue();
            shop.Catalog.TryGetTable("dbo", "customers", out var customers).ShouldBeTrue();
            var check = customers.Constraints.ShouldHaveSingleItem();
            check.Name.ShouldBe("ck_email");
            check.CheckExpression.ShouldBe("is_email(Email) AND LENGTH(Email) < 100");
            customers.Owner.ShouldBe(DatabaseObjectOwner.Schema);
            volatileRefusal.Message.ShouldStartWith("Function 'is_email_volatile' is VOLATILE, and a CHECK admits only IMMUTABLE functions.", Case.Sensitive);
            volatileAddition.Message.ShouldBe(volatileRefusal.Message);
            (await RowsAsync(again, "SELECT Id FROM customers")).ShouldBe([[1L]]);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    /// <summary>
    /// The build binds every declared CHECK to the frozen catalog in phase 3 and refuses one that does
    /// not bind with <c>CS03101</c>, naming the engine, the database, the table and the constraint,
    /// before the engine exists, so no file is touched.
    /// </summary>
    /// <param name="predicate">The declared predicate.</param>
    /// <param name="reason">The start of the reason the refusal gives.</param>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Functions: a declared CHECK that does not bind is refused in phase 3, before any file")]
    [InlineData("slugify(Email) <> ''",
        "Unknown function 'slugify'. Register it on the engine's builder (SqlDatabaseEngineBuilder.Functions) before Build.")]
    [InlineData("Email <> '' -- not empty", "its SQL text 'Email <> '' -- not empty' is not exactly one SQL expression (")]
    [InlineData("Email <> '' /* not empty", "its SQL text 'Email <> '' /* not empty' is not exactly one SQL expression (")]
    [InlineData("is_email(Email) + 1 > 0", "Function 'is_email' returns BOOLEAN, where the CHECK needs a number.")]
    [InlineData("is_email(Email) = 1", "Function 'is_email' returns BOOLEAN, where the CHECK needs a value that compares with INTEGER.")]
    [InlineData("is_email_volatile(Email)",
        "Function 'is_email_volatile' is VOLATILE, and a CHECK admits only IMMUTABLE functions. Register the function as " +
        "SqlFunctionVolatility.Immutable if its result depends on nothing but its arguments.")]
    [InlineData("is_email(Email, 1)",
        "CS01006: Function 'is_email' takes exactly 1 argument but was called with 2. Accepted: is_email(TEXT).")]
    [InlineData("is_email(Id)",
        "CS01006: Function 'is_email' has no overload that accepts argument types (BIGINT). Accepted: is_email(TEXT).")]
    [InlineData("Id > 0) OR (1 = 1", "its SQL text 'Id > 0) OR (1 = 1' is not exactly one SQL expression (")]
    [InlineData("Id > 0 ORDER BY Id", "its SQL text 'Id > 0 ORDER BY Id' is not exactly one SQL expression (")]
    [InlineData("COUNT(Id) > 0", "Function 'COUNT' is not supported in CHECK.")]
    public async Task Build_DeclaredCheckThatDoesNotBind_ShouldBeRefusedBeforeAnyFile(string predicate, string reason)
    {
        string root = NewRoot();
        try
        {
            // Arrange
            SqlDatabaseEngine? product = null;
            var builder = DeclaringBuilder(root, predicate);
            builder.AddWorker(engine =>
            {
                product = engine;
                throw new InvalidOperationException("The engine must not be created.");
            });

            // Act
            var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await builder.BuildAsync());

            // Assert
            if (reason.StartsWith("CS01006: ", StringComparison.Ordinal))
            {
                failure.ShouldHaveDiagnostic("CS01006");
                reason = reason["CS01006: ".Length..];
            }

            failure.Message.ShouldStartWith(
                "CS03101: SQL engine 'sql-functions' cannot provision database 'shop': CHECK constraint 'ck_email' on table " +
                $"'customers' does not bind: {reason}", Case.Sensitive);
            failure.Message.ShouldEndWith(" Nothing was opened or written.", Case.Sensitive);
            failure.InnerException.ShouldBeAssignableTo<DatabaseException>();
            product.ShouldBeNull();
            Directory.Exists(root).ShouldBeFalse();
        }
        finally
        {
            DeleteRoot(root);
        }
    }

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
                $"{reason}, so the constraint cannot be evaluated and the write is refused. Register the function on the engine's builder " +
                "(SqlDatabaseEngineBuilder.Functions), or drop the constraint.";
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
                $"{unregisteredFunction}: CHECK constraint 'ck_email' on table 'dbo.customers' calls function '{signature}', {reason}, so the " +
                "constraint cannot be evaluated and the write is refused. Register the function on the engine's builder " +
                "(SqlDatabaseEngineBuilder.Functions), or drop the constraint.");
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
    public async Task Build_DeclaredDatabaseWhoseCheckFunctionChangedItsResult_ShouldFailWithCohsqle009()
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
            var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await builder.BuildAsync());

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
    /// A stored call of a standard-library name that no built-in takes, <c>upper(email, 2)</c>, can only
    /// have called an application's overload of that name (DDL checks every call's arguments, #1189,
    /// and no format before the current one opens): once the next engine no longer registers the
    /// overload, the database opens and each write that would evaluate the CHECK fails with
    /// <c>CS01009</c>, as for any application function (owner decision 65).
    /// </summary>
    /// <param name="stored">How the CHECK was stored: by DDL over the overload, or straight into the catalog.</param>
    /// <param name="predicate">The stored predicate.</param>
    /// <param name="signature">The call as the failure names it.</param>
    /// <param name="mismatch">The arity failure the reason quotes.</param>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Functions: a stored call of a standard-library name no built-in takes opens and refuses writes with CS01009")]
    [InlineData("ddl", "upper(email, 2) <> ''", "upper(TEXT, INTEGER)",
        "CS01006: Function 'upper' takes exactly 1 argument but was called with 2. Accepted: UPPER(TEXT).")]
    [InlineData("catalog", "ABS(id, 1) > 0", "ABS(BIGINT, INTEGER)",
        "CS01006: Function 'ABS' takes exactly 1 argument but was called with 2. Accepted: ABS(numeric).")]
    [InlineData("catalog", "id > 0 AND UPPER(email, email) IS NOT NULL", "UPPER(TEXT, TEXT)",
        "CS01006: Function 'UPPER' takes exactly 1 argument but was called with 2. Accepted: UPPER(TEXT).")]
    public async Task Open_StoredStandardNameCallNoBuiltInTakes_ShouldOpenAndRefuseWrites(string stored, string predicate, string signature, string mismatch)
    {
        string root = NewRoot();
        try
        {
            // Arrange
            await using (var engine = await BuildAsync(static functions => functions.Add(
                SqlScalarFunction.Create("upper", static (string text, long times) => string.Concat(Enumerable.Repeat(text, (int)times)),
                    SqlFunctionVolatility.Immutable)), root))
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
                $"this engine registers accepts ({mismatch}), so the constraint cannot be evaluated and the write is refused. Register the " +
                "function on the engine's builder (SqlDatabaseEngineBuilder.Functions), or drop the constraint.");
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
    public async Task Build_DeclaredDatabaseWithUnresolvedStoredCheck_ShouldFailWithCohsqle009()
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
            var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await builder.BuildAsync());
            await using var repaired = await BuildAsync(RegisterIsEmail, root, declare: "shop");

            // Assert
            failure.ShouldHaveMessage(
                $"{unregisteredFunction}: SQL engine 'sql-functions', database 'shop': CHECK constraint 'ck_email' on table 'dbo.customers' " +
                "calls function 'is_email(TEXT)', which this engine does not register. The engine declares this database, so its build " +
                "fails before the engine accepts work: register the function on the engine's builder (SqlDatabaseEngineBuilder.Functions), " +
                "or drop the constraint through an engine that does not declare the database.");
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
    /// The imperative apply binds a schema's declared CHECKs before any step runs, as the build does,
    /// and refuses one that does not bind with <c>CS03105</c>.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Functions: an imperative apply refuses a declared CHECK that does not bind before any step")]
    public async Task ApplySchemaAsync_CheckThatDoesNotBind_ShouldBeRefusedBeforeAnyStep()
    {
        // Arrange
        await using var engine = await BuildAsync(RegisterIsEmail);
        var shop = await engine.CreateDatabaseAsync("shop");
        var schema = SqlSchema.Compile("shop", declaration => declaration.Table<Customer>("customers", table =>
        {
            table.Key(customer => customer.Id);
            table.Column(customer => customer.Email);
            table.Check("ck_email", "is_email_volatile(Email)");
        }));

        // Act
        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await shop.ApplySchemaAsync(schema));

        // Assert
        failure.Message.ShouldStartWith(
            "CS03105: SQL engine 'sql-functions', database 'shop': SQL schema 'shop': CHECK constraint 'ck_email' on table " +
            "'customers' does not bind: Function 'is_email_volatile' is VOLATILE", Case.Sensitive);
        failure.Message.ShouldEndWith(" Nothing was changed.", Case.Sensitive);
        shop.Catalog.Tables.ShouldBeEmpty();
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
        rows.Select(row => (string)row[0]!).ShouldBe(engine.Functions.Select(function => function.Name).Concat(new[] { "COALESCE", "NULLIF", "GROUPING", "GROUPING_ID", "CASE", "CAST", "EXTRACT" }));
        rows.Single(row => Equals(row[0], "UPPER")).ShouldBe(["UPPER", "SCALAR", "TEXT", 1L, "TEXT", "IMMUTABLE", "RETURNS NULL ON NULL INPUT", "YES", "NO", null, null]);
        rows.Single(row => Equals(row[0], "COUNT") && Equals(row[2], "*")).ShouldBe(["COUNT", "AGGREGATE", "*", 0L, "BIGINT", null, "RETURNS NULL ON NULL INPUT", "YES", "NO", null, null]);
        rows.Single(row => Equals(row[0], "COUNT") && Equals(row[2], "ANY")).ShouldBe(["COUNT", "AGGREGATE", "ANY", 1L, "BIGINT", null, "RETURNS NULL ON NULL INPUT", "YES", "NO", null, null]);
        rows.Single(row => Equals(row[0], "SUM")).ShouldBe(["SUM", "AGGREGATE", "ANYNUMERIC", 1L, "NUMERIC", null, "RETURNS NULL ON NULL INPUT", "YES", "NO", null, null]);
        rows.Single(row => Equals(row[0], "clamp")).ShouldBe(["clamp", "SCALAR", "BIGINT, BIGINT, BIGINT", 3L, "BIGINT", "IMMUTABLE", "RETURNS NULL ON NULL INPUT", "NO", "NO", null, null]);
        rows.Single(row => Equals(row[0], "is_missing")).ShouldBe(["is_missing", "SCALAR", "ANY", 1L, "BOOLEAN", "IMMUTABLE", "CALLED ON NULL INPUT", "NO", "NO", null, null]);
        rows.Single(row => Equals(row[0], "median")).ShouldBe(["median", "AGGREGATE", "DOUBLE", 1L, "DOUBLE", null, "RETURNS NULL ON NULL INPUT", "NO", "NO", null, null]);
        rows.Single(row => Equals(row[0], "COALESCE")).ShouldBe(["COALESCE", "SPECIAL FORM", null, null, null, null, null, "YES", "NO", null, null]);
        rows.Single(row => Equals(row[0], "GROUPING")).ShouldBe(["GROUPING", "SPECIAL FORM", null, null, null, null, null, "YES", "NO", null, null]);
        rows.Single(row => Equals(row[0], "GROUPING_ID")).ShouldBe(["GROUPING_ID", "SPECIAL FORM", null, null, null, null, null, "YES", "NO", null, null]);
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
        folded.ShouldBe([[-42L, 5L, 7L], [-42L, 5L, 7L], [-42L, 5L, 7L]]);
        doubled.Calls.ShouldBe(1);
        overEmpty.ShouldBeEmpty();
        overflow.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS02002");
    }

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

    private static SqlDatabaseEngineBuilder DeclaringBuilder(string root, string predicate)
    {
        var builder = SqlDatabaseEngine.CreateBuilder("sql-functions");
        builder.Options.RootPath = root;
        RegisterIsEmail(builder.Functions);
        builder.AddDatabase("shop", database => database.Schema(schema => schema.Table<Customer>("customers", table =>
        {
            table.Key(customer => customer.Id);
            table.Column(customer => customer.Email);
            table.Check("ck_email", predicate);
        })));
        return builder;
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

    private sealed record Customer(long Id, string Email);
}
