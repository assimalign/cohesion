using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Sql.Schema.Migrations;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Sdk.Database.Tasks;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Sdk.Database.Tests;

[CollectionDefinition(nameof(MigrationAlterColumnParityTests), DisableParallelization = true)]
[Collection(nameof(MigrationAlterColumnParityTests))]
public sealed class MigrationAlterColumnParityTests
{
    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Missing and explicit-only assignment casts refuse both migration files")]
    public void Execute_NoBuiltInAssignment_ShouldMatchEngineRefusal()
    {
        foreach (var item in MigrationAlterColumnCases.AssignmentRefusals())
        {
            // Arrange
            using var directory = new TemporaryDirectory();
            var log = new RecordingBuildEngine();
            var current = MigrationAlterColumnCases.Schema(item.Previous);
            var desired = MigrationAlterColumnCases.Schema(item.Desired);
            var task = MigrationSql.CreateTask(directory, log, current, desired);
            var expected = Should.Throw<SqlSchemaMigrationException>(() => MigrationSql.Render(current, desired));

            // Act
            bool created = task.Execute();

            // Assert
            created.ShouldBeFalse(item.Name);
            expected.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02064");
            var error = log.Errors.ShouldHaveSingleItem();
            error.Code.ShouldBe("CS02064");
            error.Message.ShouldBe(expected.Message);
            error.Message.ShouldNotBeNull().ShouldContain($"column 'Value' from {item.From} to {item.To}", Case.Sensitive);
            Directory.GetFiles(directory.File("migrations/orders")).Select(Path.GetFileName).ShouldBe(["0001_initial.schema.json"]);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Integer widening writes the BIGINT statement")]
    public void Execute_IntegerWidening_ShouldEmitBigInt()
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        var current = MigrationAlterColumnCases.Schema(new("Value", DatabaseType.Int32, true));
        var desired = MigrationAlterColumnCases.Schema(new("Value", DatabaseType.Int64, true));
        var task = MigrationSql.CreateTask(directory, new RecordingBuildEngine(), current, desired);

        // Act
        bool created = task.Execute();

        // Assert
        created.ShouldBeTrue();
        MigrationSql.Statements(task).ShouldBe(["ALTER TABLE dbo.Orders ALTER COLUMN Value TYPE BIGINT;"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - An array baseline fails schema validation before migration rendering")]
    public void Execute_ArrayBaseline_ShouldRefuseUnsupportedStorage()
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        var log = new RecordingBuildEngine();
        var current = MigrationAlterColumnCases.Schema(new("Value", DatabaseType.Boolean, true));
        var desired = MigrationAlterColumnCases.Schema(new("Value", DatabaseType.String, true));
        var task = MigrationSql.CreateTask(directory, log, current, desired);
        string baseline = directory.File("migrations/orders/0001_initial.schema.json");
        File.WriteAllText(baseline, current.CanonicalDocument.Replace(
            $"\"type\":{(int)DatabaseType.Boolean},", $"\"type\":{(int)DatabaseType.Array},", StringComparison.Ordinal));

        // Act
        bool created = task.Execute();

        // Assert
        created.ShouldBeFalse();
        var error = log.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe("COHDBSDK206");
        var refusal = Should.Throw<SqlSchemaValidationException>(() => SqlCompiledSchemaSerializer.Read(baseline));
        refusal.Diagnostics.ShouldAllBe(d => d.Code == "CS03101");
        error.Message.ShouldBe(refusal.Message);
        error.Message.ShouldNotBeNull().ShouldContain("Database type 'Array' is not a supported stored value type.", Case.Sensitive);
        Directory.GetFiles(directory.File("migrations/orders")).Select(Path.GetFileName).ShouldBe(["0001_initial.schema.json"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - ALTER DEFAULT: incompatible typed defaults fail before either output is written")]
    [InlineData(false)]
    [InlineData(true)]
    public void Execute_DateDefaultOnInteger_ShouldRefuseBeforeWritingMigration(bool baseline)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        var engine = new RecordingBuildEngine();
        var plain = MigrationAlterColumnCases.Schema(new("Value", DatabaseType.Int32, true));
        var defaulted = MigrationAlterColumnCases.Schema(new("Value", DatabaseType.Int32, true, DefaultLiteral: "7"));
        var task = MigrationSql.CreateTask(directory, engine, baseline ? defaulted : plain, baseline ? plain : defaulted);
        string path = directory.File(baseline ? "migrations/orders/0001_initial.schema.json" : "schemas/orders.schema.json");
        File.WriteAllText(path, defaulted.CanonicalDocument.Replace(
            "\"defaultLiteral\":\"7\"", "\"defaultLiteral\":\"DATE '2026-01-02'\"", StringComparison.Ordinal));

        // Act
        bool created = task.Execute();

        // Assert
        created.ShouldBeFalse();
        var error = engine.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe("COHDBSDK206");
        string message = error.Message.ShouldNotBeNull();
        message.ShouldContain("tables.Orders.columns.Value.defaultLiteral", Case.Sensitive);
        message.ShouldContain("DATE '2026-01-02'", Case.Sensitive);
        Directory.GetFiles(directory.File("migrations/orders")).Select(Path.GetFileName).ShouldBe(["0001_initial.schema.json"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - ALTER payloads: invalid raw type metadata cannot enter a validated declaration")]
    public void Schema_InvalidTypeMetadata_ShouldRefuseBeforePlanning()
    {
        // Arrange / Act / Assert: direct-plan golden shapes that cannot reach the SDK writer.
        foreach (var item in MigrationAlterColumnCases.InvalidDeclarations())
        {
            var refusal = Should.Throw<SqlSchemaValidationException>(() => MigrationAlterColumnCases.Schema(item.Column), item.Name);
            refusal.Diagnostics.ShouldAllBe(d => d.Code == "CS03101");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - ALTER COLUMN: every declaration shape matches script statements and refusals")]
    public void Execute_AlterColumnCorpus_ShouldMatchEngine()
    {
        foreach (var item in MigrationAlterColumnCases.All())
        {
            if (item.Desired.CustomType is "select" or "LOCALTIME" or "ANYELEMENT")
            {
                Should.Throw<SqlSchemaValidationException>(() => MigrationAlterColumnCases.Schema(item.Desired))
                    .Errors.ShouldContain(error => error.Code == SqlSchemaValidationErrorCode.UnsupportedType);
                continue;
            }
            MigrationSql.VerifyFile(item.Name, MigrationAlterColumnCases.Schema(item.Previous),
                MigrationAlterColumnCases.Schema(item.Desired));
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - ALTER COLUMN: default-only changes keep the planner's destructive opt-in")]
    [InlineData(null, "1")]
    [InlineData("1", null)]
    public void Execute_DefaultChangeWithoutOptIn_ShouldMatchPlannerRefusal(string? previous, string? desired)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        var current = MigrationAlterColumnCases.Schema(new("Value", DatabaseType.Int32, true, DefaultLiteral: previous));
        var target = MigrationAlterColumnCases.Schema(new("Value", DatabaseType.Int32, true, DefaultLiteral: desired), destructive: false);
        var engine = new RecordingBuildEngine();
        var task = MigrationSql.CreateTask(directory, engine, current, target);
        var refusal = Should.Throw<SqlSchemaMigrationException>(() => SqlSchemaMigrationPlanner.PlanForScript(current, target));

        // Act
        bool created = task.Execute();

        // Assert
        created.ShouldBeFalse();
        var error = engine.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe(refusal.Diagnostics[0].Code);
        error.Message.ShouldBe(refusal.Message);
        Directory.GetFiles(directory.File("migrations/orders")).Select(Path.GetFileName).ShouldBe(["0001_initial.schema.json"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - A pure column reorder produces no migration with either policy")]
    [InlineData(false)]
    [InlineData(true)]
    public void Execute_ReorderedColumns_ShouldReportNoChanges(bool destructive)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        var current = MigrationAlterColumnCases.Schema(new("Value", DatabaseType.Int32, true));
        var table = current.Tables[0];
        var desired = new SqlCompiledSchema(current.Format, current.Name, destructive, [],
            [new(table.Name, table.Schema, table.Columns.Reverse().ToArray(), table.PrimaryKey, [], [])], []);
        var engine = new RecordingBuildEngine();
        var task = MigrationSql.CreateTask(directory, engine, current, desired);
        SqlSchemaMigrationPlanner.PlanForScript(current, desired).IsEmpty.ShouldBeTrue();

        // Act
        bool created = task.Execute();

        // Assert
        created.ShouldBeFalse();
        engine.Errors.ShouldHaveSingleItem().Code.ShouldBe("COHDBSDK204");
        Directory.GetFiles(directory.File("migrations/orders")).Select(Path.GetFileName).ShouldBe(["0001_initial.schema.json"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - ALTER DEFAULT: invalid literals preserve the engine's precise refusal reason")]
    [InlineData("1 + 2")]
    [InlineData("CURRENT_TIMESTAMP")]
    [InlineData("'unterminated")]
    [InlineData("1); DROP TABLE Orders; --")]
    [InlineData("1 ORDER BY Id")]
    [InlineData("1; --")]
    [InlineData("-(1 + 2)")]
    [InlineData("-'text'")]
    [InlineData("nextval('s')")]
    [InlineData("1 + nextval('s')")]
    [InlineData("CAST('s' AS REGCLASS)")]
    [InlineData("NEXT VALUE FOR s")]
    [InlineData("(SELECT nextval('s') FROM Orders)")]
    public void Execute_InvalidAlterDefault_ShouldRetainEngineReason(string literal)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        var current = MigrationAlterColumnCases.Schema(new("Value", DatabaseType.Int32, true));
        var desired = MigrationAlterColumnCases.Schema(new("Value", DatabaseType.Int32, true, DefaultLiteral: literal));
        var engine = new RecordingBuildEngine();
        var task = MigrationSql.CreateTask(directory, engine, current, desired);
        var refusal = Should.Throw<SqlSchemaMigrationException>(() => MigrationSql.Render(current, desired));

        // Act
        bool created = task.Execute();

        // Assert
        created.ShouldBeFalse();
        engine.Errors.ShouldHaveSingleItem().Code.ShouldBe(refusal.Diagnostics[0].Code);
        engine.Errors[0].Message.ShouldBe(refusal.Message);
        Directory.GetFiles(directory.File("migrations/orders")).Select(Path.GetFileName).ShouldBe(["0001_initial.schema.json"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - ALTER DEFAULT: grouped declarations retain declaration and guard limits")]
    [InlineData(0, "1", true)]
    [InlineData(1, "1", false)]
    [InlineData(0, "nextval('s')", false)]
    public void Execute_NestingBoundary_ShouldMatchEngine(int offset, string expression, bool supported)
    {
        // Arrange: use the same explicit stack for engine and task parsing on every platform.
        int depth = SqlQueryParserOptions.DefaultExpressionNestingLimit + offset;
        string literal = new string('(', depth) + expression + new string(')', depth);
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var current = MigrationAlterColumnCases.Schema(new("Value", DatabaseType.Int32, true));
                var desired = MigrationAlterColumnCases.Schema(new("Value", DatabaseType.Int32, true, DefaultLiteral: literal));
                var table = current.Tables[0];
                var beforeAdd = new SqlCompiledSchema(current.Format, current.Name, true, [],
                    [new(table.Name, table.Schema, [table.Columns[0]], table.PrimaryKey, [], [])], []);
                string? refusal = supported ? null : offset == 1 ? "CS03059" : "CS03074";

                // Act / Assert
                MigrationSql.VerifyFile("create", null, desired, refusal).Length.ShouldBe(supported ? 1 : 0);
                MigrationSql.VerifyFile("add", beforeAdd, desired, refusal).Length.ShouldBe(supported ? 1 : 0);
                var altered = MigrationSql.VerifyFile("alter", current, desired, refusal);
                if (supported)
                {
                    altered.ShouldBe(["ALTER TABLE dbo.Orders ALTER COLUMN Value SET DEFAULT 1;"]);
                }

                if (offset == 1)
                {
                    // The declaration fails at 257, but validation of already-rendered SQL uses the higher ceiling.
                    string sql = $"CREATE TABLE dbo.Orders (Value INT NULL DEFAULT {literal});";
                    new SqlQueryParser().Parse(sql).Diagnostics.ShouldContain(d => d.Code == "CS00006");
                    var plan = SqlSchemaMigrationPlanner.PlanForScript(null, current);
                    CreateDatabaseMigrationTask.WriteMigration("0001_initial", plan, [sql]).ShouldEndWith(sql + "\n", Case.Sensitive);
                }
            }
            catch (Exception exception) { failure = exception; }
        }, 16 * 1024 * 1024) { IsBackground = true };

        // Act
        thread.Start();

        // Assert
        thread.Join(TimeSpan.FromSeconds(30)).ShouldBeTrue();
        failure.ShouldBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - ALTER COLUMN: empty/populated files round-trip against both add-on registration forms")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Execute_TypeDefaultAndNullabilityChange_ShouldMatchTypedCatalog(bool populated, bool registerSchema)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        SqlSchema previous = Declaration(wide: false);
        SqlSchema desired = Declaration(wide: true);
        await using (var initial = await Builder(directory.File("typed"), previous, registerSchema).BuildAsync(timeout.Token))
        {
            if (populated)
            {
                var database = await initial.OpenDatabaseAsync("orders", timeout.Token);
                await using var session = await database.CreateSessionAsync(timeout.Token);
                await session.ExecuteAsync("INSERT INTO Orders (Id) VALUES (1)", cancellationToken: timeout.Token);
            }
        }
        await using var sdkEngine = SqlDatabaseEngine.Create("sdk", new SqlDatabaseEngineOptions { RootPath = directory.File("sdk") });
        var sdkDatabase = await sdkEngine.CreateDatabaseAsync("orders", cancellationToken: timeout.Token);
        await using var sdkSession = await sdkDatabase.CreateSessionAsync(timeout.Token);
        var log = new RecordingBuildEngine();
        var initialTask = MigrationSql.CreateTask(directory, log, null, previous.Compile());
        initialTask.Execute().ShouldBeTrue();
        var initialStatements = MigrationSql.Statements(initialTask);
        initialStatements.ShouldBe(MigrationSql.Render(null, previous.Compile()));
        foreach (string statement in initialStatements)
        {
            await sdkSession.ExecuteAsync(statement, cancellationToken: timeout.Token);
        }
        if (populated)
        {
            await sdkSession.ExecuteAsync("INSERT INTO Orders (Id) VALUES (1)", cancellationToken: timeout.Token);
        }
        var migration = MigrationSql.CreateTask(directory, log, null, desired.Compile());

        // Act
        migration.Execute().ShouldBeTrue(string.Join("; ", log.Errors.Select(error => error.Message)));
        var changes = MigrationSql.Statements(migration);
        changes.ShouldBe(MigrationSql.Render(previous.Compile(), desired.Compile()));
        foreach (string statement in changes)
        {
            await sdkSession.ExecuteAsync(statement, cancellationToken: timeout.Token);
        }
        using var recorder = new EventSourceRecorder(EventSource.GetSources().Single(source =>
            source.Name == "Assimalign.Cohesion.Database.Sql"), EventLevel.Informational);
        await using var typedEngine = await Builder(directory.File("typed"), desired, registerSchema).BuildAsync(timeout.Token);
        var typedDatabase = await typedEngine.OpenDatabaseAsync("orders", timeout.Token);
        await using var typedSession = await typedDatabase.CreateSessionAsync(timeout.Token);
        await typedSession.ExecuteAsync("INSERT INTO Orders (Id) VALUES (2)", cancellationToken: timeout.Token);
        await sdkSession.ExecuteAsync("INSERT INTO Orders (Id) VALUES (2)", cancellationToken: timeout.Token);

        // Assert: compare the public catalog, then stored values and new DEFAULT/NOT NULL enforcement.
        const string catalog = "SELECT COLUMN_NAME, DATA_TYPE, IS_NULLABLE, COLUMN_DEFAULT, CHARACTER_MAXIMUM_LENGTH, NUMERIC_PRECISION, NUMERIC_SCALE " +
            "FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = 'dbo' AND TABLE_NAME = 'Orders' ORDER BY ORDINAL_POSITION";
        (await RowsAsync(sdkSession, catalog, timeout.Token)).ShouldBe(await RowsAsync(typedSession, catalog, timeout.Token));
        (await RowsAsync(sdkSession, "SELECT Id, Value FROM Orders ORDER BY Id", timeout.Token)).ShouldBe(
            populated ? ["1|1", "2|2"] : ["2|2"]);
        (await RowsAsync(typedSession, "SELECT Id, Value FROM Orders ORDER BY Id", timeout.Token)).ShouldBe(
            await RowsAsync(sdkSession, "SELECT Id, Value FROM Orders ORDER BY Id", timeout.Token));
        await Should.ThrowAsync<DatabaseException>(async () => await sdkSession.ExecuteAsync(
            "INSERT INTO Orders (Id, Value) VALUES (3, NULL)", cancellationToken: timeout.Token));
        await Should.ThrowAsync<DatabaseException>(async () => await typedSession.ExecuteAsync(
            "INSERT INTO Orders (Id, Value) VALUES (3, NULL)", cancellationToken: timeout.Token));
        typedDatabase.Provisioning?.FailureCode.ShouldBeNull();
        recorder.Events.Count(item => item.EventName == "ScriptApplied" &&
            item.Payload is { Count: >= 3 } payload && (string?)payload[0] == "typed" &&
            (string?)payload[1] == "orders" && ((string)payload[2]!).StartsWith("cs1.", StringComparison.Ordinal)).ShouldBe(1);
    }

    private static SqlDatabaseEngineBuilder Builder(string root, SqlSchema schema, bool registerSchema)
    {
        var builder = SqlDatabaseEngine.CreateBuilder("typed");
        builder.Options.RootPath = root;
        if (registerSchema) { builder.AddDatabase(schema); }
        else { builder.AddDatabase("orders", database => database.Schema(schema)); }
        return builder;
    }

    private static SqlSchema Declaration(bool wide) => SqlSchema.Create("orders", db =>
    {
        db.AllowDestructiveChanges();
        db.Schema(schema =>
        {
            if (wide)
            {
                schema.Table("Orders", table =>
                {
                    table.Column("Id").BigintType().NotNull();
                    table.Constraint("PK_Orders").PrimaryKey("Id");
                    table.Column("Value").BigintType().NotNull().Default(2L);
                });
            }
            else
            {
                schema.Table("Orders", table =>
                {
                    table.Column("Id").BigintType().NotNull();
                    table.Constraint("PK_Orders").PrimaryKey("Id");
                    table.Column("Value").IntType().Default((int?)1);
                });
            }
        });
    });

    private static async Task<string[]> RowsAsync(SqlDatabaseSession session, string query, CancellationToken cancellationToken = default)
    {
        await using var result = (await session.ExecuteAsync(query, cancellationToken: cancellationToken)).ShouldBeAssignableTo<DatabaseResultSet>();
        var rows = new List<string>();
        await foreach (var row in result.GetRowsAsync(cancellationToken))
        {
            rows.Add(string.Join("|", Enumerable.Range(0, row.FieldCount).Select(index => Convert.ToString(row.GetValue(index), CultureInfo.InvariantCulture) ?? "<null>")));
        }
        return rows.ToArray();
    }
}
