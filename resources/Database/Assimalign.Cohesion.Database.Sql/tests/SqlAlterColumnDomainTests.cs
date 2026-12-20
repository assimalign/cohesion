using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Sdk.Database.Tests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlAlterColumnDomainTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Domain lookup resolves quoted and bare DDL to the same registration")]
    public async Task Resolve_QuotedAndBareDomainNames_ShouldUseTheSameRegistration()
    {
        // Arrange
        var domain = SqlType.CreateDomain("type", SqlType.Integer);
        var builder = SqlDatabaseEngine.CreateBuilder("domains");
        builder.Types.Add(domain);
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("orders", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        await session.ExecuteAsync("CREATE TABLE Orders (a type, b TYPE, c \"Type\", d \"TYPE\")", cancellationToken: CancellationToken.None);

        // Assert
        engine.Types.Resolve("TYPE", out _).ShouldBeSameAs(domain);
        engine.Types.Resolve("\"Type\"", out _).ShouldBeSameAs(domain);
        database.Catalog.TryGetTable("dbo", "Orders", out var table).ShouldBeTrue();
        table.Columns.Select(column => column.DomainName).ShouldBe(["type", "type", "type", "type"]);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Reserved ALTER COLUMN actions cannot name domains in registrations, SQL or migrations")]
    [InlineData("set")]
    [InlineData("SET")]
    [InlineData("Set")]
    [InlineData("drop")]
    [InlineData("DROP")]
    [InlineData("Drop")]
    [InlineData("add")]
    [InlineData("ADD")]
    [InlineData("Add")]
    [InlineData("restart")]
    [InlineData("RESTART")]
    [InlineData("Restart")]
    public async Task CreateDomain_ReservedAlterColumnAction_ShouldRefuseRegistrationDdlAndMigration(string name)
    {
        // Arrange
        var builder = SqlDatabaseEngine.CreateBuilder("domains");
        var column = new CompiledSchemaColumn("Value", DatabaseType.Int32, true, CustomType: name);
        var current = MigrationAlterColumnCases.Schema(column);
        var required = MigrationAlterColumnCases.Schema(column with { IsNullable = false });
        var plan = SqlSchemaMigrationPlanner.Plan(current, required);

        // Act
        var native = Should.Throw<ArgumentException>(() => builder.Types.Add(SqlType.CreateDomain(name, SqlType.Integer)));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("orders", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var bare = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync($"CREATE DOMAIN {name} AS INT", cancellationToken: CancellationToken.None));
        var quoted = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync($"CREATE DOMAIN \"{name}\" AS INT", cancellationToken: CancellationToken.None));
        var migration = Should.Throw<SqlSchemaMigrationException>(() => SqlMigrationScriptGenerator.Generate(plan, current));

        // Assert
        native.ParamName.ShouldBe("name");
        native.Message.ShouldContain("SQL keyword", Case.Sensitive);
        // Bare SET is a statement boundary. All other spellings reach domain validation.
        string[] bareCodes = name.Equals("SET", StringComparison.OrdinalIgnoreCase)
            ? ["CS00003", "CS00003", "CS00009"] : ["CS03301"];
        bare.Diagnostics.Select(item => item.Code).ShouldBe(bareCodes);
        quoted.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03301");
        database.Catalog.Domains.ShouldBeEmpty();
        migration.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03105");
        migration.Message.ShouldContain("SQL keyword", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - ALTER COLUMN plans and applies full definitions for a domain named type")]
    [InlineData("type")]
    [InlineData("TYPE")]
    [InlineData("Type")]
    public async Task Generate_DomainNamedType_ShouldPlanAndApplyFullDefinitions(string name)
    {
        // Arrange
        var builder = SqlDatabaseEngine.CreateBuilder("domains");
        builder.Types.Add(SqlType.CreateDomain(name, SqlType.Integer));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("orders", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        foreach (string? literal in new string?[] { null, "1" })
        {
            var column = new CompiledSchemaColumn("Value", DatabaseType.Int32, true, CustomType: name, DefaultLiteral: literal);
            var current = MigrationAlterColumnCases.Schema(column);
            var required = MigrationAlterColumnCases.Schema(column with { IsNullable = false });
            var create = SqlMigrationScriptGenerator.Generate(SqlSchemaMigrationPlanner.Plan(null, current)).Steps.Single();
            await session.ExecuteAsync(create.Request, CancellationToken.None);

            // Act
            var script = SqlMigrationScriptGenerator.Generate(SqlSchemaMigrationPlanner.Plan(current, required), current);

            // Assert
            var step = script.Steps.ShouldHaveSingleItem();
            step.Kind.ShouldBe("AlterColumn");
            string suffix = literal is null ? "" : " DEFAULT 1";
            step.StatementText.ShouldBe($"ALTER TABLE dbo.Orders ALTER COLUMN Value \"{name}\" NOT NULL{suffix};");
            step.RollbackStatementText.ShouldBe($"ALTER TABLE dbo.Orders ALTER COLUMN Value \"{name}\" NULL{suffix};");
            await CheckDefinitionAsync(database, session, step.Request, name, false, literal, CancellationToken.None);
            await CheckDefinitionAsync(database, session, step.RollbackRequest.ShouldNotBeNull(), name, true, literal, CancellationToken.None);
            await session.ExecuteAsync("DROP TABLE Orders", cancellationToken: CancellationToken.None);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - A nullable domain spelling change records an AlterColumn step")]
    public void Generate_CaseOnlyDomainChange_ShouldRecordFullDefinition()
    {
        // Arrange
        var column = new CompiledSchemaColumn("Value", DatabaseType.Int32, true, CustomType: "type");
        var plan = MigrationAlterColumnCases.Plan(column, column with { CustomType = "Type" });

        // Act
        var step = SqlMigrationScriptGenerator.Generate(plan).Steps.ShouldHaveSingleItem();

        // Assert
        step.Kind.ShouldBe("AlterColumn");
        step.StatementText.ShouldBe("ALTER TABLE dbo.Orders ALTER COLUMN Value \"Type\" NULL;");
        step.RollbackStatementText.ShouldBe("ALTER TABLE dbo.Orders ALTER COLUMN Value \"type\" NULL;");
        step.Request.Statement.SqlExpression.ShouldBeOfType<SqlAlterTableExpression>().Action.ShouldBeOfType<SqlAlterColumnAction>();
        step.RollbackRequest.ShouldNotBeNull().Statement.SqlExpression.ShouldBeOfType<SqlAlterTableExpression>().Action.ShouldBeOfType<SqlAlterColumnAction>();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Typed migration records a full definition when making a domain column nullable")]
    public async Task ApplySchemaAsync_DomainNamedType_ShouldRecordAlterColumn()
    {
        // Arrange
        var builder = SqlDatabaseEngine.CreateBuilder("domains");
        builder.Types.Add(SqlType.CreateDomain("type", SqlType.Integer));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("orders", CancellationToken.None);
        var column = new CompiledSchemaColumn("Value", DatabaseType.Int32, false, CustomType: "type");
        await database.ApplySchemaAsync(MigrationAlterColumnCases.Schema(column), CancellationToken.None);
        var target = MigrationAlterColumnCases.Schema(column with { IsNullable = true, CustomType = "Type" });
        SqlCatalogPendingMigration? intent = null;
        database.SchemaProvisioner.JointStage = stage =>
        {
            if (stage == "IntentDurable") { intent = database.Catalog.PendingMigration; }
        };

        // Act
        var result = await database.ApplySchemaAsync(target, CancellationToken.None);

        // Assert
        result.OperationCount.ShouldBe(1);
        var step = intent.ShouldNotBeNull().Steps.Single(item => item.ObjectName == "Value");
        step.Kind.ShouldBe("Joint/AlterColumn");
        database.Catalog.PendingMigration.ShouldBeNull();
        database.Catalog.TryGetTable("dbo", "Orders", out var table).ShouldBeTrue();
        var applied = table.FindColumn("Value").ShouldNotBeNull();
        applied.IsNullable.ShouldBeTrue();
        applied.DomainName.ShouldBe("type");
    }

    private static async Task CheckDefinitionAsync(SqlDatabase database, SqlDatabaseSession session, SqlQueryRequest request,
        string name, bool nullable, string? literal, CancellationToken cancellationToken = default)
    {
        // Arrange
        var alter = request.Statement.SqlExpression.ShouldBeOfType<SqlAlterTableExpression>();
        var definition = alter.Action.ShouldBeOfType<SqlAlterColumnAction>().Column;
        definition.DataType.ShouldBe($"\"{name}\"");
        definition.IsNullable.ShouldBe(nullable);
        var planner = new SqlPlanner(database.Catalog, null, database.Definitions.Functions);

        // Act
        var plan = planner.Plan(alter).ShouldBeOfType<SqlAlterColumnPlan>();
        await session.ExecuteAsync(request, cancellationToken);

        // Assert
        plan.TypeChange.ShouldBeFalse();
        (plan.Column.DomainName, plan.Column.IsNullable, plan.Column.DefaultLiteral).ShouldBe((name, nullable, literal));
        database.Catalog.TryGetTable("dbo", "Orders", out var table).ShouldBeTrue();
        var applied = table.FindColumn("Value").ShouldNotBeNull();
        (applied.DomainName, applied.IsNullable, applied.DefaultLiteral).ShouldBe((name, nullable, literal));
    }
}
