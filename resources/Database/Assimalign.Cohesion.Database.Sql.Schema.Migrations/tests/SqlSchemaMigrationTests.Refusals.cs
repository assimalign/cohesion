using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlSchemaMigrationTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Transition refusal: Should stop before the first script")]
    [InlineData("drop table", "CS03105", "items")]
    [InlineData("drop key", "CS03105", "items")]
    [InlineData("replace key", "CS03105", "items")]
    [InlineData("domain", "CS03105", "Money")]
    [InlineData("required", "CS03105", "Count")]
    [InlineData("null default", "CS03105", "Count")]
    [InlineData("nonliteral", "CS03105", "Count")]
    [InlineData("sequence", "CS03074", "Count")]
    [InlineData("conversion", "CS02064", "Id")]
    [InlineData("reserved", "CS03101", "__cohesion_schema")]
    [InlineData("changes", "CS03101", "__cohesion_changes")]
    [InlineData("native", "CS03204", "Money")]
    [InlineData("native mismatch", "CS03204", "Money")]
    [InlineData("unknown column", "CS03101", "schemas.Sales.tables.Items.constraints.Positive.expression")]
    [InlineData("collision", "CS03204", "items")]
    [InlineData("bad check", "CS00003", "bad_check")]
    [InlineData("bad default", "CS03059", "Count")]
    [InlineData("built-in storage", "CS03101", "Id")]
    [InlineData("invalid declaration", "CS03101", "items")]
    public async Task BuildAsync_Refusal_ShouldNotStartAnyScript(string scenario, string code, string subject)
    {
        // Arrange
        var basic = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
        })));
        SqlSchema? initial = scenario switch
        {
            "domain" => MoneySchema(10),
            "reserved" or "changes" or "collision" or "native" or "native mismatch" or "built-in storage" or "bad check" or "invalid declaration"
                or "unknown column" => null,
            _ => basic,
        };
        if (initial is not null) { await using var seed = await ApplyAsync(initial); }
        if (scenario == "collision")
        {
            await using var seed = await Builder().AddDatabase("app").BuildAsync();
            await ExecuteAsync(seed, "CREATE TABLE items (Id INT)");
        }
        var desired = scenario switch
        {
            "domain" or "native" or "native mismatch" => MoneySchema(12),
            "unknown column" => SalesSchema("Cots > 0"),
            "collision" => basic,
            _ => SqlSchema.Create("app", db =>
            {
                if (scenario is not ("drop key" or "replace key" or "drop table")) { db.AllowDestructiveChanges(); }
                db.Schema(s =>
                {
                    if (scenario == "drop table") { return; }
                    // A key change is allowed with the opt-in, so the key cases leave it out.
                    if (scenario == "conversion")
                    {
                        s.Table("items", t =>
                        {
                            t.Column("Id").DateType().NotNull();
                            t.Constraint("PK_items").PrimaryKey("Id");
                        });
                        return;
                    }
                    string table = scenario switch { "reserved" => "__cohesion_schema", "changes" => "__COHESION_CHANGES", _ => "items" };
                    s.Table(table, t =>
                    {
                        if (scenario == "built-in storage") { t.Column("Id").CustomType("BIGINT"); }
                        else { t.Column("Id").IntType().NotNull(); }
                        if (scenario == "replace key") { t.Column("Count").IntType(); t.Constraint("PK_items").PrimaryKey("Count"); }
                        else if (scenario != "drop key") { t.Constraint("PK_items").PrimaryKey("Id"); }
                        if (scenario == "required") { t.Column("Count").IntType().NotNull(); }
                        if (scenario == "null default") { t.Column("Count").IntType().NotNull().DefaultSql("NULL"); }
                        if (scenario == "nonliteral") { t.Column("Count").IntType().NotNull().DefaultSql("1+2"); }
                        if (scenario == "sequence") { t.Column("Count").IntType().NotNull().DefaultSql("nextval('counter')"); }
                        if (scenario == "bad default") { t.Column("Count").IntType().NotNull().DefaultSql("'unterminated"); }
                        if (scenario == "bad check") { t.Constraint("bad_check").Check("Id > 0); DROP TABLE items; --"); }
                    });
                    if (scenario == "invalid declaration") { s.Table("items", t => t.Column("Id").IntType()); }
                });
            }),
        };
        var builder = Builder();
        if (scenario == "native") { builder.Types.Add(SqlType.CreateDomain("Money", SqlType.Decimal(12, 2))); }
        if (scenario == "native mismatch") { builder.Types.Add(SqlType.CreateDomain("Money", SqlType.Integer)); }
        builder.AddDatabase("app", db =>
        {
            db.Script("earlier", "CREATE TABLE earlier (Id INT)");
            db.Schema(desired);
        });

        // Act
        var refusal = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await builder.BuildAsync());

        // Assert
        refusal.Diagnostics[0].Code.ShouldBe(code);
        refusal.Message.ShouldContain("migrations");
        refusal.Message.ShouldContain("app");
        refusal.Message.ShouldContain(subject);
        if (scenario is "drop key" or "replace key") { refusal.Message.ShouldContain("primary key 'PK_items'"); }
        if (initial is not null) { refusal.Message.ShouldContain(initial.Compile().Hash); }
        await using (var reopened = await Builder().BuildAsync())
        {
            var after = await ValuesAsync(reopened, tables);
            after.ShouldNotContain("earlier");
            if (initial is null) { after.ShouldNotContain("__cohesion_schema"); }
            else { (await ValuesAsync(reopened, revisions)).ShouldBe([initial.Compile().Hash]); }
        }
        if (scenario == "unknown column")
        {
            var corrected = SalesSchema("Cost > 0");
            await using var applied = await ApplyAsync(corrected);
            (await ValuesAsync(applied, revisions)).ShouldBe([corrected.Compile().Hash]);
        }

        static SqlSchema SalesSchema(string check) => SqlSchema.Create("app", db => db.Schema("Sales", s =>
            s.Table("Items", t =>
            {
                t.Column("Cost").IntType();
                t.Constraint("Positive").Check(check);
            })));
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Returning to an older document needs its destructive opt-in")]
    public async Task BuildAsync_OlderDeclaration_ShouldApplyTheSameGate()
    {
        // Arrange
        var old = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
        })));
        var newer = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
            t.Column("Note").TextType();
        })));
        await using (var first = await ApplyAsync(old)) { }
        await using (var upgrade = await ApplyAsync(newer)) { }

        // Act
        var error = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(old));

        // Assert
        error.Diagnostics[0].Code.ShouldBe("CS03105");
        error.Message.ShouldContain("items.Note");
        await using var verified = await ApplyAsync(newer, SqlProvisioningMode.Verify);
        (await ValuesAsync(verified, revisions)).ShouldBe([old.Compile().Hash, newer.Compile().Hash]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Verify refuses missing and mismatching records without executing scripts")]
    public async Task BuildAsync_Verify_ShouldReadOnlyTheAppliedDocument()
    {
        // Arrange
        var initial = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
        })));
        var changed = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
            t.Column("Note").TextType();
        })));
        await using (var seed = await Builder().AddDatabase("app").BuildAsync())
        { await ExecuteAsync(seed, "CREATE TABLE unrelated (Id INT)"); }

        // Act
        var missing = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(initial, SqlProvisioningMode.Verify));
        await using (var engine = await ApplyAsync(initial)) { }
        var drift = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(changed, SqlProvisioningMode.Verify));

        // Assert
        missing.Diagnostics[0].Code.ShouldBe("CS03103");
        drift.Diagnostics[0].Code.ShouldBe("CS03103");
        drift.Message.ShouldContain(initial.Compile().Hash);
        drift.Message.ShouldContain(changed.Compile().Hash);
        await using var verified = await ApplyAsync(initial, SqlProvisioningMode.Verify);
        (await ValuesAsync(verified, revisions)).ShouldBe([initial.Compile().Hash]);
        (await ValuesAsync(verified, tables)).ShouldContain("unrelated");
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Registration checks builder lifetime, name and duplicate declarations")]
    public async Task Schema_Registration_ShouldValidateInputs()
    {
        // Arrange
        var schema = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
        })));
        SqlDatabaseBuilder? captured = null;
        var builder = Builder().AddDatabase("app", db =>
        {
            captured = db;
            Should.Throw<ArgumentNullException>(() => db.Schema((SqlSchema)null!));
            Should.Throw<ArgumentNullException>(() => db.Schema((Action<SqlSchemaBuilder>)null!));
            Should.Throw<ArgumentException>(() => db.Schema(SqlSchema.Create("other", _ => { })));
            db.Schema(schema);
            Should.Throw<InvalidOperationException>(() => db.Schema(schema));
        });
        SqlDatabaseBuilder? unused = null;
        builder.AddDatabase("other", db => unused = db);

        // Act
        await using var engine = await builder.BuildAsync();

        // Assert
        Should.Throw<InvalidOperationException>(() => captured!.Schema(schema));
        Should.Throw<InvalidOperationException>(() => unused!.Schema(_ => { }));
        Should.Throw<ArgumentNullException>(() => Builder().AddDatabase((SqlSchema)null!));
    }
}
