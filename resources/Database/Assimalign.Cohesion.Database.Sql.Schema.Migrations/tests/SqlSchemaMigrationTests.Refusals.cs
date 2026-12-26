using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlSchemaMigrationTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Compile-time refusals prevent even the earlier static script")]
    [InlineData("drop table", "CS03105", "items")]
    [InlineData("drop key", "CS03105", "items")]
    [InlineData("replace key", "CS03105", "items")]
    [InlineData("domain", "CS03105", "Money")]
    [InlineData("principal", "CS03105", "reader")]
    [InlineData("grant", "CS03105", "reader")]
    [InlineData("required", "CS03105", "Count")]
    [InlineData("null default", "CS03105", "Count")]
    [InlineData("nonliteral", "CS03105", "Count")]
    [InlineData("sequence", "CS03074", "Count")]
    [InlineData("conversion", "CS02064", "Id")]
    [InlineData("reserved", "CS03101", "__cohesion_schema")]
    [InlineData("native", "CS03204", "Money")]
    [InlineData("collision", "CS03204", "items")]
    [InlineData("bad check", "CS00003", "bad_check")]
    [InlineData("bad default", "CS03059", "Count")]
    [InlineData("native storage", "CS02055", "items.Id")]
    [InlineData("built-in storage", "CS02055", "Id")]
    [InlineData("invalid declaration", "CS03101", "items")]
    public async Task BuildAsync_Refusal_ShouldNotStartAnyScript(string scenario, string code, string subject)
    {
        // Arrange
        var basic = SqlSchema.Create("app", s => s.Table<Item>("items", t => t.Key(x => x.Id)));
        SqlSchema? initial = scenario switch
        {
            "domain" => MoneySchema(10),
            "principal" or "grant" or "reserved" or "collision" or "native" or "native storage" or "built-in storage" or "bad check" or "invalid declaration" => null,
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
            "domain" or "native" => MoneySchema(12),
            "collision" => basic,
            _ => SqlSchema.Create("app", s =>
            {
                if (scenario == "drop table") { return; }
                // A key change is allowed with the opt-in, so the key cases leave it out.
                if (scenario is not ("drop key" or "replace key")) { s.AllowDestructiveChanges(); }
                if (scenario == "conversion")
                {
                    s.Table<DateRow>("items", t => t.Key(x => x.Id));
                    return;
                }
                s.Table<Item>(scenario == "reserved" ? "__cohesion_schema" : "items", t =>
                {
                    if (scenario == "native storage") { t.Column(x => x.Id, "counter_type"); }
                    else if (scenario == "built-in storage") { t.Column(x => x.Id, "BIGINT"); }
                    else { t.Column(x => x.Id); }
                    if (scenario == "replace key") { t.Key(x => x.Count); }
                    else if (scenario != "drop key") { t.Key(x => x.Id); }
                    if (scenario == "required") { t.Column(x => x.Count); }
                    if (scenario == "null default") { t.DefaultSql(x => x.Count, "NULL"); }
                    if (scenario == "nonliteral") { t.DefaultSql(x => x.Count, "1+2"); }
                    if (scenario == "sequence") { t.DefaultSql(x => x.Count, "nextval('counter')"); }
                    if (scenario == "bad default") { t.DefaultSql(x => x.Count, "'unterminated"); }
                    if (scenario == "bad check") { t.Check("bad_check", "Id > 0); DROP TABLE items; --"); }
                });
                if (scenario == "principal") { s.Principal("reader", _ => { }); }
                if (scenario == "grant") { s.Principal("reader", p => p.Grant(SqlPermission.Read, "items")); }
                if (scenario == "invalid declaration") { s.Table<Extra>("items", t => t.Key(x => x.Id)); }
            }),
        };
        var builder = Builder();
        if (scenario == "native storage") { builder.Types.Add(SqlType.CreateDomain("counter_type", SqlType.Decimal(10, 2))); }
        if (scenario == "native") { builder.Types.Add(SqlType.CreateDomain("Money", SqlType.Decimal(12, 2))); }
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
        await using var reopened = await Builder().BuildAsync();
        var after = await ValuesAsync(reopened, tables);
        after.ShouldNotContain("earlier");
        if (initial is null) { after.ShouldNotContain("__cohesion_schema"); }
        else { (await ValuesAsync(reopened, revisions)).ShouldBe([initial.Compile().Hash]); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Returning to an older document needs its destructive opt-in")]
    public async Task BuildAsync_OlderDeclaration_ShouldApplyTheSameGate()
    {
        // Arrange
        var old = SqlSchema.Create("app", s => s.Table<Item>("items", t => t.Key(row => row.Id)));
        var newer = SqlSchema.Create("app", s => s.Table<Item>("items", t => { t.Key(row => row.Id); t.Column(row => row.Note); }));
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
        var initial = SqlSchema.Create("app", s => s.Table<Item>("items", t => t.Key(row => row.Id)));
        var changed = SqlSchema.Create("app", s => s.Table<Item>("items", t => { t.Key(row => row.Id); t.Column(row => row.Note); }));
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
        var schema = SqlSchema.Create("app", s => s.Table<Item>("items", t => t.Key(x => x.Id)));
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

    private sealed record DateRow(DateOnly Id);
}
