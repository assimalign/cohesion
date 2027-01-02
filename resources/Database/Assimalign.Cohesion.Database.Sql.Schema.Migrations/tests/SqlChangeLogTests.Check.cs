using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlChangeLogTests
{
    private const string outcomes = "SELECT outcome FROM dbo.__cohesion_changes ORDER BY position";
    private const string digests = "SELECT schema_digest FROM dbo.__cohesion_changes ORDER BY position";
    private const string logFailure = "SQL engine 'changelog', database 'app', change log. ";

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should run the log at its first call and check the finished declaration in either order")]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task BuildAsync_CheckInEitherOrder_ShouldKeepScriptOrderAndSkipOnRestart(bool logFirst, bool reusable)
    {
        // Arrange
        var calls = new List<int>();
        static void Declare(SqlSchemaBuilder schema) => schema.Table("Items", table => table.Column("Id").IntType());
        var declaration = SqlSchema.Create("app", db => db.Schema(Declare));
        string digest = declaration.Compile().Hash;
        SqlDatabaseEngineBuilder Start(SqlProvisioningMode mode)
        {
            var builder = Builder();
            builder.Functions.Add(SqlScalarFunction.Create("observe", (int value) => { calls.Add(value); return value; }));
            return builder.AddDatabase("app", db =>
            {
                void Schema()
                {
                    if (reusable) { db.Schema(declaration); }
                    else { db.Schema(Declare); }
                }
                if (!logFirst) { Schema(); }
                db.Script("before", "CREATE TABLE Audit (Id INT); INSERT INTO Audit VALUES (observe(1))");
                db.ChangeLog(log => log.ChangeSet("items").Sql("CREATE TABLE Items (Id INT); INSERT INTO Items VALUES (observe(2))"));
                db.Script("after", "INSERT INTO Audit VALUES (observe(4))");
                db.ChangeLog(log => log.ChangeSet("more").Sql("INSERT INTO Items VALUES (observe(3))"));
                if (logFirst) { Schema(); }
                db.Provisioning = mode;
            });
        }

        // Act
        await using (var engine = await Start(SqlProvisioningMode.Apply).BuildAsync(CancellationToken.None))
        {
            calls.ShouldBe([2, 3, 1, 2, 3, 4]);
            (await ValuesAsync(engine, tables)).ShouldBe(["__cohesion_changes", "Audit", "Items"], ignoreOrder: true);
            (await ValuesAsync(engine, recordedIds)).ShouldBe(["items", "more", "schema"]);
            (await ValuesAsync(engine, recordedRuns)).ShouldBe([1L, 1L, 1L]);
            (await ValuesAsync(engine, digests)).ShouldBe([null, null, digest]);
            var checksums = await ValuesAsync(engine, "SELECT checksum FROM dbo.__cohesion_changes ORDER BY position");
            string log = $"ITEMS\n{checksums[0]}\nMORE\n{checksums[1]}\n";
            checksums[2].ShouldBe("1:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(log))));
            (await ValuesAsync(engine, "SELECT body FROM dbo.__cohesion_changes WHERE outcome = 'Checked'")).ShouldBe([null]);
        }
        await using (var restart = await Start(SqlProvisioningMode.Apply).BuildAsync(CancellationToken.None)) { }
        await using (var verify = await Start(SqlProvisioningMode.Verify).BuildAsync(CancellationToken.None)) { }

        // Assert
        calls.ShouldBe([2, 3, 1, 2, 3, 4]);
        await using var reopened = await Builder().AddDatabase("app", db => db.Scripts((_, receipts, _) =>
        {
            receipts.Single(r => r.Name == $"cl1.1.check.{digest}").IsComplete.ShouldBeTrue();
            return new([]);
        })).BuildAsync(CancellationToken.None);
        (await ValuesAsync(reopened, outcomes)).ShouldBe(["Applied", "Applied", "Checked"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should check a new or changed declaration on a current log without writing in Verify")]
    public async Task BuildAsync_CheckWithoutPendingWork_ShouldRehearseOnlyUncoveredDeclarations()
    {
        // Arrange
        int calls = 0;
        var declared = SqlSchema.Create("app", db => db.Schema(schema => schema.Table("Items", t => t.Column("Id").IntType())));
        var changed = SqlSchema.Create("app", db => db.Schema(schema => schema.Table("Items", t => t.Column("Id").BigintType())));
        SqlDatabaseEngineBuilder Start(SqlSchema? schema, SqlProvisioningMode mode = SqlProvisioningMode.Apply, bool append = false)
        {
            var builder = Builder();
            builder.Functions.Add(SqlScalarFunction.Create("observe", (int value) => { calls++; return value; }));
            return builder.AddDatabase("app", db =>
            {
                if (schema is not null) { db.Schema(schema); }
                db.ChangeLog(log =>
                {
                    log.ChangeSet("items").Sql("CREATE TABLE Items (Id INT); INSERT INTO Items VALUES (observe(1))");
                    if (append) { log.ChangeSet("extra").Sql("INSERT INTO Items VALUES (2)"); }
                });
                db.Provisioning = mode;
            });
        }
        await using (var seed = await Start(null).BuildAsync(CancellationToken.None)) { }
        calls.ShouldBe(2);

        // Act and assert
        await using (var verify = await Start(declared, SqlProvisioningMode.Verify).BuildAsync(CancellationToken.None))
        {
            calls.ShouldBe(3);
            (await ValuesAsync(verify, outcomes)).ShouldBe(["Applied"]);
        }
        await using (var firstCheck = await Start(declared).BuildAsync(CancellationToken.None))
        {
            calls.ShouldBe(4);
            (await ValuesAsync(firstCheck, recordedRuns)).ShouldBe([1L, 2L]);
        }
        foreach (var mode in new[] { SqlProvisioningMode.Apply, SqlProvisioningMode.Verify })
        {
            var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () =>
                await Start(changed, mode).BuildAsync(CancellationToken.None));
            failure.Diagnostics[0].Code.ShouldBe("CS03101");
            failure.Message.ShouldBe(logFailure + "table dbo.Items, column Id: the change log produces INTEGER, the schema declares BIGINT.");
        }
        calls.ShouldBe(6);
        var pending = await Should.ThrowAsync<SqlSchemaMigrationException>(async () =>
            await Start(declared, SqlProvisioningMode.Verify, append: true).BuildAsync(CancellationToken.None));
        pending.Diagnostics[0].Code.ShouldBe("CS03103");
        calls.ShouldBe(6);
        await using (var extra = await Start(null, append: true).BuildAsync(CancellationToken.None))
        {
            calls.ShouldBe(7);
            (await ValuesAsync(extra, outcomes)).ShouldBe(["Applied", "Checked", "Applied"]);
        }
        await using (var verify = await Start(declared, SqlProvisioningMode.Verify, append: true).BuildAsync(CancellationToken.None))
        {
            calls.ShouldBe(8);
            (await ValuesAsync(verify, outcomes)).ShouldBe(["Applied", "Checked", "Applied"]);
        }
        await using var current = await Start(declared, append: true).BuildAsync(CancellationToken.None);
        calls.ShouldBe(9);
        (await ValuesAsync(current, recordedRuns)).ShouldBe([1L, 2L, 3L, 4L]);
        (await ValuesAsync(current, outcomes)).ShouldBe(["Applied", "Checked", "Applied", "Checked"]);
    }

    private SqlDatabaseEngineBuilder Notes(bool longer, bool declareNote, SqlProvisioningMode mode = SqlProvisioningMode.Apply)
        => Builder().AddDatabase("app", db =>
        {
            db.ChangeLog(log =>
            {
                log.ChangeSet("create").Sql("CREATE TABLE T (Id INT)");
                if (longer) { log.ChangeSet("note").Sql("ALTER TABLE T ADD COLUMN Note TEXT"); }
            });
            db.Schema(s => s.Table("T", t =>
            {
                t.Column("Id").IntType();
                if (declareNote) { t.Column("Note").TextType(); }
            }));
            db.Provisioning = mode;
        });

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should reject the old declaration with the longer log before and after an older start")]
    [InlineData(SqlProvisioningMode.Apply)]
    [InlineData(SqlProvisioningMode.Verify)]
    public async Task BuildAsync_LongerLog_ShouldRejectTheOldDeclaration(SqlProvisioningMode mode)
    {
        // Arrange
        await using (var current = await Notes(true, true).BuildAsync(CancellationToken.None)) { }

        // Act and assert
        await RefuseAsync();
        await using (var older = await Notes(false, false).BuildAsync(CancellationToken.None))
        { (await ValuesAsync(older, outcomes)).ShouldBe(["Applied", "Applied", "Checked", "Checked"]); }
        await RefuseAsync();

        async Task RefuseAsync()
        {
            var error = await Should.ThrowAsync<SqlSchemaMigrationException>(async () =>
            {
                await using var engine = await Notes(true, false, mode).BuildAsync(CancellationToken.None);
            });
            error.Diagnostics[0].Code.ShouldBe("CS03101");
            error.Message.ShouldBe(logFailure + "table dbo.T, column Note: only the change log produces it.");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should reuse both checks when older and newer releases alternate")]
    [InlineData(SqlProvisioningMode.Apply)]
    [InlineData(SqlProvisioningMode.Verify)]
    public async Task BuildAsync_AlternatingReleases_ShouldSkipRehearsalAndScripts(SqlProvisioningMode mode)
    {
        // Arrange
        await using (var seed = await Notes(false, false).BuildAsync(CancellationToken.None)) { }
        List<object?> history;
        await using (var upgraded = await Notes(true, true).BuildAsync(CancellationToken.None))
        {
            await ExecuteAsync(upgraded, "INSERT INTO T VALUES (1, 'newer')");
            (await ValuesAsync(upgraded, outcomes)).ShouldBe(["Applied", "Checked", "Applied", "Checked"]);
            history = await ValuesAsync(upgraded, allRows);
        }
        var source = EventSource.GetSources().Single(s => s.Name == "Assimalign.Cohesion.Database.Sql");
        using var scripts = new EventSourceRecorder(source, EventLevel.Informational);

        // Act
        await using (var older = await Notes(false, false, mode).BuildAsync(CancellationToken.None))
        { (await ValuesAsync(older, "SELECT Note FROM T")).ShouldBe(["newer"]); }
        await using var current = await Notes(true, true, mode).BuildAsync(CancellationToken.None);

        // Assert
        (await ValuesAsync(current, allRows)).ShouldBe(history);
        scripts.Events.Where(e => e.EventName == "ScriptApplied").ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should check a reordered log once and ignore comments and metadata")]
    public async Task BuildAsync_ReorderedLog_ShouldCheckOnlyTheNewOrder()
    {
        // Arrange
        SqlDatabaseEngineBuilder Start(bool reverse, bool edited = false) => Builder().AddDatabase("app", db =>
        {
            db.ChangeLog(log =>
            {
                void Table() => log.ChangeSet("create").Sql("CREATE TABLE T (Id INT)");
                if (!reverse) { Table(); }
                if (edited)
                {
                    log.ChangeSet("READ").Sql("SELECT /* edited */ 1")
                        .Author("Ada").Comment("new").Rollback("SELECT 2").RunOnChange();
                }
                else { log.ChangeSet("read").Sql("SELECT /* original */ 1"); }
                if (reverse) { Table(); }
            });
            db.Schema(s => s.Table("T", t => t.Column("Id").IntType()));
        });
        await using (var first = await Start(false).BuildAsync(CancellationToken.None)) { }

        // Act
        await using (var reordered = await Start(true).BuildAsync(CancellationToken.None))
        { (await ValuesAsync(reordered, recordedRuns)).ShouldBe([1L, 1L, 1L, 2L]); }
        await using var edited = await Start(true, edited: true).BuildAsync(CancellationToken.None);

        // Assert
        (await ValuesAsync(edited, outcomes)).ShouldBe(["Applied", "Applied", "Checked", "Checked"]);
        var hashes = await ValuesAsync(edited, "SELECT checksum FROM dbo.__cohesion_changes WHERE outcome = 'Checked'");
        hashes[0].ShouldNotBe(hashes[1]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should resume a failed data change with a new declaration and another change set")]
    public async Task BuildAsync_CheckAfterDataFailure_ShouldResumeTheOriginalScriptAndCheckTheNewDocument()
    {
        // Arrange
        SqlDatabaseEngineBuilder Start(int release, SqlProvisioningMode mode = SqlProvisioningMode.Apply)
            => Builder().AddDatabase("app", db =>
            {
                db.ChangeLog(log =>
                {
                    log.ChangeSet("items").Sql("CREATE TABLE Items (Id INT, CONSTRAINT PK PRIMARY KEY (Id))");
                    if (release >= 2) { log.ChangeSet("load").Sql("INSERT INTO Items VALUES (1); INSERT INTO Items VALUES (2)"); }
                    if (release >= 3) { log.ChangeSet("note").Sql("ALTER TABLE Items ADD COLUMN Note TEXT"); }
                });
                db.Schema(schema => schema.Table("Items", table =>
                {
                    table.Column("Id").IntType().NotNull();
                    table.Constraint("PK").PrimaryKey("Id");
                    if (release >= 3) { table.Column("Note").TextType(); }
                }));
                db.Provisioning = mode;
            });
        await using (var first = await Start(1).BuildAsync(CancellationToken.None))
        { await ExecuteAsync(first, "INSERT INTO Items VALUES (2)"); }
        var failed = await Should.ThrowAsync<SqlScriptException>(async () => await Start(2).BuildAsync(CancellationToken.None));
        failed.Message.ShouldContain("Script 'cl1.2.apply.load', statement 2 failed.", Case.Sensitive);
        var verify = await Should.ThrowAsync<SqlSchemaMigrationException>(async () =>
            await Start(3, SqlProvisioningMode.Verify).BuildAsync(CancellationToken.None));
        verify.Diagnostics[0].Code.ShouldBe("CS03202");
        await using (var repair = await Builder().BuildAsync(CancellationToken.None))
        { await ExecuteAsync(repair, "DELETE FROM Items WHERE Id = 2"); }

        // Act
        await using var current = await Start(3).BuildAsync(CancellationToken.None);

        // Assert
        (await ValuesAsync(current, "SELECT Id FROM Items ORDER BY Id")).ShouldBe([1, 2]);
        (await ValuesAsync(current, recordedIds)).ShouldBe(["items", "schema", "load", "note", "schema"]);
        (await ValuesAsync(current, recordedRuns)).ShouldBe([1L, 1L, 2L, 3L, 3L]);
        var hashes = await ValuesAsync(current, digests);
        hashes[1].ShouldNotBe(hashes[4]);
    }
}
