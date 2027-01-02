using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlSchemaMigrationTests
{
    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - An invalid row can be repaired without repeating a committed addition")]
    public async Task BuildAsync_InterruptedCheck_ShouldRequireTheOriginalDeclaration()
    {
        // Arrange
        var source = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
        })));
        var target = SqlSchema.Create("app", db =>
        {
            db.Schema("Interrupted", _ => { });
            db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
            t.Column("Note").TextType();
            t.Constraint("positive").Check("Id > 0");
            }));
        });
        await using (var initial = await ApplyAsync(source))
        { await ExecuteAsync(initial, "INSERT INTO items (Id) VALUES (-1)"); }

        // Act
        var failed = await Should.ThrowAsync<SqlScriptException>(() => ApplyAsync(target));
        var verify = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(target, SqlProvisioningMode.Verify));
        var changed = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(source));

        // Assert
        failed.Message.ShouldContain("Script 'cs1.", Case.Sensitive);
        failed.InnerException.ShouldBeOfType<SqlConstraintViolationException>().ConstraintName.ShouldBe("positive");
        verify.Diagnostics[0].Code.ShouldBe("CS03202");
        changed.Diagnostics[0].Code.ShouldBe("CS03202");
        changed.Message.ShouldContain(target.Compile().Hash);
        await using (var repair = await Builder().BuildAsync())
        {
            (await ValuesAsync(repair, "SELECT SCHEMA_NAME FROM INFORMATION_SCHEMA.SCHEMATA")).ShouldContain("Interrupted");
            (await ValuesAsync(repair, columns)).ShouldBe(["Id", "Note"]);
            (await ValuesAsync(repair, revisions)).ShouldBe([source.Compile().Hash]);
            await ExecuteAsync(repair, "UPDATE items SET Id = 1, Note = 'preserved'");
        }
        await using (var resumed = await ApplyAsync(target))
        {
            (await ValuesAsync(resumed, revisions)).ShouldBe([source.Compile().Hash, target.Compile().Hash]);
            (await ValuesAsync(resumed, "SELECT Note FROM items")).ShouldBe(["preserved"]);
        }
        await using var current = await ApplyAsync(target, SqlProvisioningMode.Verify);
        (await ValuesAsync(current, revisions)).Count.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - A matching record does not conceal a fresh index collision")]
    public async Task BuildAsync_HandwrittenIndex_ShouldLeaveTheRecordedDocumentAuthoritative()
    {
        // Arrange
        var first = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
            t.Column("Note").TextType();
        })));
        var second = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
            t.Column("Note").TextType();
            t.Index("IX_items_Note").BTree("Note");
        })));
        await using (var engine = await ApplyAsync(first)) { }
        await using (var hand = await Builder().AddDatabase("app", db =>
            db.Script("manual", "CREATE INDEX IX_items_Note ON dbo.items (Note)")).BuildAsync()) { }
        await using (var verified = await ApplyAsync(first, SqlProvisioningMode.Verify)) { }

        // Act
        var builder = Builder().AddDatabase("app", db =>
        {
            db.Script("before-index", "CREATE TABLE earlier (Id INT)");
            db.Schema(second);
        });
        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await builder.BuildAsync());

        // Assert
        failure.Diagnostics[0].Code.ShouldBe("CS03204");
        failure.Message.ShouldContain("IX_items_Note");
        await using var reopened = await Builder().BuildAsync();
        (await ValuesAsync(reopened, tables)).ShouldNotContain("earlier");
        (await ValuesAsync(reopened, revisions)).ShouldBe([first.Compile().Hash]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - A reduced parse grant refuses a large INSERT before any effects")]
    public async Task BuildAsync_LimitedMemory_ShouldRespectTheEngineParser()
    {
        // Arrange
        var builder = Builder();
        builder.Options.StatementMemoryBudget = 65536;
        var large = Padded(1048576);
        builder.AddDatabase("app", db =>
        {
            db.Script("before-large", "CREATE TABLE earlier (Id INT)");
            db.Schema(large);
        });

        // Act
        var failure = await Should.ThrowAsync<SqlScriptException>(async () => await builder.BuildAsync());

        // Assert
        failure.Diagnostics[0].Code.ShouldBe("CS05114");
        await using var reopened = await Builder().BuildAsync();
        (await ValuesAsync(reopened, tables)).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - An initial script ends with deterministic change and document inserts")]
    public void Compile_Initial_ShouldMatchCanonicalScriptBytes()
    {
        // Arrange
        var document = SqlSchema.Compile("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
        })));
        var bytes = Encoding.UTF8.GetBytes(document.CanonicalDocument);
        string encoded = Convert.ToBase64String(bytes);
        string identity = Convert.ToBase64String(Convert.FromHexString(document.Hash)).TrimEnd('=').Replace('/', '_').Replace('+', '-');
        const string create = "CREATE TABLE dbo.items (Id INT NOT NULL, CONSTRAINT PK_items PRIMARY KEY (Id));\n";

        // Act
        var script = SqlSchemaSupplier.Compile(new(0, null, document.Hash), null, document, CancellationToken.None, out _);

        // Assert
        script.Name.ShouldBe("cs1.0.-." + identity);
        script.Sql.ShouldBe(
            "CREATE TABLE dbo.__cohesion_schema (revision BIGINT NOT NULL, part INT NOT NULL, parts INT NOT NULL, " +
            "digest VARCHAR(64) NOT NULL, payload TEXT NOT NULL, PRIMARY KEY (revision, part));\n" +
            create +
            "INSERT INTO dbo.__cohesion_changes (position, run, id, checksum, outcome, applied_at, schema_digest, body)\n" +
            "SELECT COALESCE(MAX(position), 0) + 1, COALESCE(MAX(run), 0) + 1, 'schema:1', " +
            $"'{SqlChangeChecksum.Compute(create)}', 'Migrated', CURRENT_TIMESTAMP, '{document.Hash}', '{create}'\n" +
            "FROM dbo.__cohesion_changes;\n" +
            "INSERT INTO dbo.__cohesion_schema (revision, part, parts, digest, payload)\n" +
            $"SELECT h.rev, v.part, 1, '{document.Hash}', v.payload\n" +
            "FROM (SELECT COALESCE(MAX(revision), 0) + 1 AS rev FROM dbo.__cohesion_schema) h\n" +
            $"CROSS JOIN (VALUES\n(0, '{encoded}')) AS v(part, payload);\n");
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Ambiguous receipt chains fail before any history query")]
    [InlineData("duplicate")]
    [InlineData("multiple pending")]
    [InlineData("missing source")]
    [InlineData("broken chain")]
    [InlineData("pending predecessor")]
    public async Task BuildAsync_InconsistentReceipts_ShouldRejectAmbiguity(string scenario)
    {
        // Arrange
        string a = new('a', 64), b = new('b', 64), c = new('c', 64);
        string first = new SqlSchemaTransition(0, null, a).Name;
        string second = scenario switch
        {
            "duplicate" => new SqlSchemaTransition(0, null, b).Name,
            "missing source" => new SqlSchemaTransition(2, a, b).Name,
            "broken chain" => new SqlSchemaTransition(1, c, b).Name,
            _ => new SqlSchemaTransition(1, a, b).Name,
        };
        var builder = Builder();
        if (scenario is "multiple pending" or "pending predecessor")
        {
            await Should.ThrowAsync<DatabaseException>(async () =>
                await Builder().AddDatabase("app", db => db.Script(first, "INSERT INTO missing VALUES (1)")).BuildAsync());
        }
        else { builder.AddDatabase("app", db => db.Script(first, "SELECT 1").Script(second, "SELECT 2")); }
        if (scenario == "multiple pending")
        {
            await Should.ThrowAsync<DatabaseException>(async () =>
                await Builder().AddDatabase("app", db => db.Script(second, "INSERT INTO missing VALUES (2)")).BuildAsync());
        }
        else
        {
            if (scenario == "pending predecessor") { builder.AddDatabase("app", db => db.Script(second, "SELECT 2")); }
            await using var recorded = await builder.BuildAsync();
        }

        // Act
        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(Padded(3072)));

        // Assert
        failure.Diagnostics[0].Code.ShouldBe("CS03201");
    }
}
