using System;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Types;

using Kind = Assimalign.Cohesion.Database.Sql.Schema.SqlSchemaMigrationOperationKind;

namespace Assimalign.Cohesion.Sdk.Database.Tests;

public sealed class MigrationScriptParityTests
{
    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Named migrations: Should emit the same qualified statements as the runtime planner")]
    public void Execute_Namespaces_ShouldMatchRuntime()
    {
        // Arrange
        var desired = SqlSchema.Compile("orders", db =>
        {
            db.Schema("Archive", _ => { });
            db.Schema("Sales", s => s.Table("Users", t =>
            {
                t.Column("Id").IntType();
                t.Constraint("PK").PrimaryKey("Id");
                t.Constraint("FK").ForeignKey("Id").References("Admin", "Users", "Id");
            }));
            db.Schema("Admin", s => s.Table("Users", t =>
            {
                t.Column("Id").IntType();
                t.Constraint("PK").PrimaryKey("Id");
                t.Constraint("FK").ForeignKey("Id").References("Sales", "Users", "Id");
            }));
        });
        var empty = SqlSchema.Compile("orders", db => db.AllowDestructiveChanges());

        // Act
        string[] create = MigrationSql.VerifyFile("cycle", null, desired);
        string[] drop = MigrationSql.VerifyFile("remove", desired, empty);

        // Assert
        create.ShouldContain("CREATE SCHEMA Archive;");
        create.ShouldContain(statement => statement.Contains("REFERENCES Admin.Users", StringComparison.Ordinal));
        create.ShouldContain(statement => statement.Contains("REFERENCES Sales.Users", StringComparison.Ordinal));
        drop.ShouldContain("DROP SCHEMA Archive RESTRICT;");
        drop.ShouldContain("DROP SCHEMA Sales RESTRICT;");
        drop.ShouldContain("DROP SCHEMA Admin RESTRICT;");
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Every representable DDL fixture matches the script in both directions")]
    public void Execute_DdlCorpus_ShouldMatchScript()
    {
        // The raw corpus also contains four invalid type declarations that fail document construction.
        foreach (var item in MigrationAlterColumnCases.DdlPlans(includeInvalidDeclarations: false))
        {
            var op = item.Plan.Operations.Single();
            string name = op.ObjectName;
            CompiledSchemaColumn existing = new(op.Kind == Kind.AddColumn ? "Existing" : name, DatabaseType.Int32, true);
            if (name.Contains('"'))
            {
                Should.Throw<SqlSchemaValidationException>(() => Schema(new(name, "dbo", [existing], null, [], [])));
                continue;
            }
            var current = op.Kind == Kind.AddTable ? null : Schema(new(name, "dbo", [existing], null, [], []));
            var column = op.Column ?? op.Table?.Columns.Single();
            if (column is not null) { column = MigrationAlterColumnCases.DocumentColumn(column); }
            if (column?.CustomType is "select" or "LOCALTIME" or "ANYELEMENT")
            {
                Should.Throw<SqlSchemaValidationException>(() => Schema(new(name, "dbo", [column], null, [], [])))
                    .Errors.ShouldContain(error => error.Code == SqlSchemaValidationErrorCode.UnsupportedType);
                continue;
            }
            var desired = Schema(new(name, "dbo",
                column is null ? [existing] : op.Table is null ? [existing, column] : [column], null,
                op.Index is null ? [] : [op.Index], op.Constraint is null ? [] : [op.Constraint]));

            MigrationSql.VerifyFile(item.Name, current, desired);
            MigrationSql.VerifyFile(item.Name + "-drop", desired, current ?? Schema());
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Dependent DDL preserves script order and exact key, predicate and constraint text")]
    [InlineData(CompiledSchemaIndexKeyOrder.AscendingNullsFirst, "")]
    [InlineData(CompiledSchemaIndexKeyOrder.AscendingNullsLast, " NULLS LAST")]
    [InlineData(CompiledSchemaIndexKeyOrder.DescendingNullsFirst, " DESC NULLS FIRST")]
    [InlineData(CompiledSchemaIndexKeyOrder.DescendingNullsLast, " DESC")]
    public void Execute_RelatedTables_ShouldPreserveScriptOrder(CompiledSchemaIndexKeyOrder order, string suffix)
    {
        // Arrange
        SqlCompiledSchema RelatedTables(DatabaseType keyType) => new(SqlCompiledSchema.CurrentFormat, "orders", true,
            [new("amount_type", DatabaseType.Decimal, 8, 2)],
            [new("Lines", "dbo", [new("OrderId", keyType, false),
                new("Qty", DatabaseType.Decimal, false, CustomType: "amount_type", DefaultLiteral: "1.25")], null,
                [new("ix_lines", ["Qty"], true, "Qty > 0", [order])],
                [new("ck_qty", CompiledSchemaConstraintKind.Check, [], null, [], new("Qty >= 0")),
                 new("fk_order", CompiledSchemaConstraintKind.Reference, ["OrderId"], "Orders", ["Id"],
                    OnDelete: CompiledSchemaReferentialAction.Cascade, OnUpdate: CompiledSchemaReferentialAction.Restrict, ReferencedSchema: "dbo")]),
             new("Orders", "dbo", [new("Id", keyType, false)], new("pk_orders", ["Id"]), [], [])], []);

        var desired = RelatedTables(DatabaseType.Int32);
        var upgraded = RelatedTables(DatabaseType.Int64);
        string index = $"CREATE UNIQUE INDEX ix_lines ON dbo.Lines (Qty{suffix}) WHERE Qty > 0;";
        const string foreignKey = "ALTER TABLE dbo.Lines ADD CONSTRAINT fk_order FOREIGN KEY (OrderId) " +
            "REFERENCES dbo.Orders (Id) ON DELETE CASCADE ON UPDATE RESTRICT;";

        // Act
        var statements = MigrationSql.VerifyFile("create", null, desired);
        var retype = MigrationSql.VerifyFile("retype", desired, upgraded);
        var drops = MigrationSql.VerifyFile("drop", desired, Schema());

        // Assert
        var genericPlan = SqlSchemaMigrationPlanner.Plan(desired, upgraded);
        var scriptPlan = SqlSchemaMigrationPlanner.PlanForScript(desired, upgraded);
        (scriptPlan.SourceHash, scriptPlan.TargetHash).ShouldBe((genericPlan.SourceHash, genericPlan.TargetHash));

        // Assert independently of the planner so a change in the shared renderer or scheduler fails here.
        statements.ShouldBe([
            "CREATE DOMAIN amount_type AS DECIMAL(8,2);",
            "CREATE TABLE dbo.Lines (OrderId INT NOT NULL, Qty amount_type NOT NULL DEFAULT 1.25);",
            "CREATE TABLE dbo.Orders (Id INT NOT NULL, CONSTRAINT pk_orders PRIMARY KEY (Id));",
            index,
            "ALTER TABLE dbo.Lines ADD CONSTRAINT ck_qty CHECK (Qty >= 0);",
            foreignKey,
        ]);
        // Retyping suspends the unchanged foreign key and rebuilds the table's partial index.
        retype.ShouldBe([
            "DROP INDEX ix_lines ON dbo.Lines;",
            "ALTER TABLE dbo.Lines DROP CONSTRAINT fk_order;",
            "ALTER TABLE dbo.Lines ALTER COLUMN OrderId TYPE BIGINT;",
            "ALTER TABLE dbo.Orders ALTER COLUMN Id TYPE BIGINT;",
            index,
            foreignKey,
        ]);
        drops.ShouldBe([
            "ALTER TABLE dbo.Lines DROP CONSTRAINT ck_qty;",
            "ALTER TABLE dbo.Lines DROP CONSTRAINT fk_order;",
            "DROP TABLE dbo.Lines;",
            "DROP TABLE dbo.Orders;",
            "DROP DOMAIN amount_type;",
        ]);
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - A safe insertion appends and a new primary key follows its columns")]
    public void Execute_InsertedColumnsAndKey_ShouldFollowScriptPolicy()
    {
        // Arrange
        CompiledSchemaColumn id = new("Id", DatabaseType.Int32, false);
        CompiledSchemaColumn note = new("note text", DatabaseType.String, true);
        CompiledSchemaColumn count = new("select", DatabaseType.Int32, false, DefaultLiteral: "7");
        var current = Schema(new("LOCALTIME", "dbo", [id], null, [], []));
        var inserted = new SqlCompiledSchema(current.Format, current.Name, false, [],
            [new("LOCALTIME", "dbo", [note, id], null, [], [])], []);
        var keyed = Schema(new("LOCALTIME", "dbo", [count, note, id], new("ABS", ["Id", "select"]), [], []));

        // Act
        var additions = MigrationSql.VerifyFile("insert", current, inserted);
        var key = MigrationSql.VerifyFile("key", inserted, keyed);

        // Assert the difference in the destructive-change gate for a non-trailing addition.
        Should.Throw<SqlSchemaMigrationException>(() => SqlSchemaMigrationPlanner.Plan(current, inserted))
            .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03105");
        additions.ShouldBe(["ALTER TABLE dbo.\"LOCALTIME\" ADD COLUMN \"note text\" TEXT NULL;"]);
        key.ShouldBe([
            "ALTER TABLE dbo.\"LOCALTIME\" ADD COLUMN \"select\" INT NOT NULL DEFAULT 7;",
            "ALTER TABLE dbo.\"LOCALTIME\" ADD CONSTRAINT \"ABS\" PRIMARY KEY (Id, \"select\");",
        ]);
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Script refusals retain their codes and leave the migration pair untouched")]
    public void Execute_UnsupportedChanges_ShouldReportSharedDiagnostics()
    {
        // Arrange
        CompiledSchemaColumn id = new("Id", DatabaseType.Int32, false);
        var plain = Schema(new("Orders", "dbo", [id], null, [], []));
        var keyed = Schema(new("Orders", "dbo", [id], new("pk", ["Id"]), [], []));

        // Act / Assert
        Should.Throw<SqlSchemaValidationException>(() => Schema(new("bad\"table", "dbo", [id], null, [], [])));
        foreach (string type in new[] { "BIGINT", "ANYELEMENT" })
        {
            Should.Throw<SqlSchemaValidationException>(() =>
                Schema(new("Orders", "dbo", [id with { CustomType = type }], null, [], [])));
        }
        var unkeyed = new SqlCompiledSchema(plain.Format, plain.Name, false, [], plain.Tables, []);
        var rekeyed = new SqlCompiledSchema(plain.Format, plain.Name, false, [],
            [new("Orders", "dbo", [id], new("new_pk", ["Id"]), [], [])], []);
        MigrationSql.VerifyFile("remove key without opt-in", keyed, unkeyed, "CS03105");
        MigrationSql.VerifyFile("replace key without opt-in", keyed, rekeyed, "CS03105");
        foreach (var desired in new[] { unkeyed, rekeyed })
        {
            Should.Throw<SqlSchemaMigrationException>(() => SqlSchemaMigrationPlanner.PlanForScript(keyed, desired)).Message
                .ShouldStartWith("Changing primary key 'pk' of table 'Orders' is a destructive migration step and was refused.");
        }
        MigrationSql.VerifyFile("key without opt-in", plain,
            new(plain.Format, plain.Name, false, [], keyed.Tables, []), "CS03105");
        Should.Throw<SqlSchemaValidationException>(() => new SqlCompiledSchema(plain.Format,
            plain.Name, true, [new("LOCALTIME", DatabaseType.Int32, null, null)], [], []));
        MigrationSql.VerifyFile("redefine domain",
            new(plain.Format, plain.Name, true, [new("amount_type", DatabaseType.Decimal, 8, 2)], [], []),
            new(plain.Format, plain.Name, true, [new("amount_type", DatabaseType.Decimal, 9, 2)], [], []), "CS03105");
        MigrationSql.VerifyFile("sequence predicate", null,
            Schema(new("Orders", "dbo", [id], null, [new("ix", ["Id"], Predicate: "nextval('s') > 0")], [])), "CS03074");
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - A removed or replaced primary key writes the statements the add-on runs (#2266)")]
    public void Execute_KeyChange_ShouldMatchScript()
    {
        // Arrange
        CompiledSchemaColumn id = new("Id", DatabaseType.Int32, false);
        var keyed = Schema(new("Orders", "dbo", [id], new("pk", ["Id"]), [], []));

        // Act
        string[] replaced = MigrationSql.VerifyFile("replace key", keyed, Schema(new("Orders", "dbo", [id], new("new_pk", ["Id"]), [], [])));
        string[] removed = MigrationSql.VerifyFile("remove key", keyed, Schema(new("Orders", "dbo", [id], null, [], [])));

        // Assert
        replaced.ShouldBe(["ALTER TABLE dbo.Orders DROP CONSTRAINT pk;", "ALTER TABLE dbo.Orders ADD CONSTRAINT new_pk PRIMARY KEY (Id);"]);
        removed.ShouldBe(["ALTER TABLE dbo.Orders DROP CONSTRAINT pk;"]);
    }

    private static SqlCompiledSchema Schema(CompiledSchemaTable? table = null)
        => new(SqlCompiledSchema.CurrentFormat, "orders", true,
            table?.Columns.FirstOrDefault(column => column.CustomType == "amount") is { } amount
                ? [new("amount", DatabaseType.Decimal, 8, amount.Scale)] : [], table is null ? [] : [table], []);
}
