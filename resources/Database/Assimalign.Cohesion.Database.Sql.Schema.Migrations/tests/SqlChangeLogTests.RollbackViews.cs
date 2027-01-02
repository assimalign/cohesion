using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlChangeLogTests
{
    private const string rolledBackBodies = "SELECT body FROM dbo.__cohesion_changes WHERE outcome = 'RolledBack' ORDER BY position";
    private const string removePhone = "ALTER TABLE T DROP COLUMN Phone";

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should restore the requested view before the first omitted change or at the end")]
    [InlineData(2, 1, true)]
    [InlineData(2, 1, false)]
    [InlineData(3, 2, false)]
    [InlineData(3, 1, false)]
    public async Task BuildAsync_TrailingViewEdits_ShouldUndoOnlyThroughTheDeclaredText(int latest, int target, bool orders)
    {
        // Arrange
        string[] views = [
            "CREATE OR REPLACE VIEW V AS SELECT Id FROM Users",
            "CREATE OR REPLACE VIEW V AS SELECT Id, A FROM Users",
            "CREATE OR REPLACE VIEW V AS SELECT Id, A, B FROM Users"
        ];
        void Declare(SqlChangeLogBuilder log, int version)
        {
            log.ChangeSet("users").Sql("CREATE TABLE Users (Id INT, A INT, B INT)");
            log.ChangeSet("v").RunOnChange().Sql(views[version - 1]).Rollback("DROP VIEW V");
            if (orders && version == latest)
            { log.ChangeSet("orders").Sql("CREATE TABLE Orders (Id INT)").Rollback("DROP TABLE Orders"); }
        }
        for (int version = 1; version <= latest; version++)
        {
            await using var upgraded = await ApplyAsync(log => Declare(log, version));
        }
        void Older(SqlChangeLogBuilder log)
        {
            Declare(log, target);
            log.AllowRollback();
        }

        // Act
        var drift = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(Older, SqlProvisioningMode.Verify));
        await using (var older = await ApplyAsync(Older)) { }
        await using var restarted = await ApplyAsync(Older);

        // Assert
        drift.Diagnostics[0].Code.ShouldBe("CS03103");
        drift.Message.ShouldBe(logFailure + "Verify found pending changes. Apply would undo " + (orders ? "orders, v." : "v."));
        string restore = "DROP VIEW V\n;\n" + views[target - 1];
        (await ValuesAsync(restarted, rolledBackBodies)).ShouldBe(orders ? ["DROP TABLE Orders", restore] : [restore]);
        (await ValuesAsync(restarted, viewColumns)).ShouldBe(target == 1 ? ["Id"] : ["Id", "A"]);
        (await ValuesAsync(restarted, "SELECT outcome FROM dbo.__cohesion_changes WHERE id = 'v' ORDER BY position"))
            .ShouldBe(latest == 2 ? ["Applied", "Reapplied", "RolledBack"] : ["Applied", "Reapplied", "Reapplied", "RolledBack"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should restore the stored view text before dropping its new column")]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task BuildAsync_RollbackAddedViewColumn_ShouldRestoreTheViewBeforeTheTable(bool replace, bool secondView)
    {
        // Arrange
        const string drop = "DROP VIEW V -- stored by the newer release";
        string prefix = replace ? "CREATE OR REPLACE VIEW V AS " : "DROP VIEW IF EXISTS V; CREATE VIEW V AS ";
        string original = prefix + "SELECT Id FROM T";
        void Declare(SqlChangeLogBuilder log, bool newer)
        {
            log.ChangeSet("t").Sql("CREATE TABLE T (Id INT); INSERT INTO T VALUES (7)");
            if (newer) { log.ChangeSet("phone").Sql("ALTER TABLE T ADD COLUMN Phone TEXT").Rollback(removePhone); }
            else { log.AllowRollback(); }
            var view = log.ChangeSet("v").RunOnChange().Sql(newer ? prefix + "SELECT Id, Phone FROM T" : original);
            if (replace) { view.Rollback(newer ? drop : "DROP VIEW V -- older text"); }
            if (newer && secondView)
            { log.ChangeSet("w").Sql("CREATE VIEW W AS SELECT Phone FROM V").Rollback("DROP VIEW W"); }
        }
        await using (var first = await ApplyAsync(log => Declare(log, false))) { }
        await using (var newer = await ApplyAsync(log => Declare(log, true)))
        { (await ValuesAsync(newer, viewColumns)).ShouldBe(["Id", "Phone"]); }

        // Act
        await using (var older = await ApplyAsync(log => Declare(log, false))) { }
        await using var restarted = await ApplyAsync(log => Declare(log, false));

        // Assert
        (await ValuesAsync(restarted, viewColumns)).ShouldBe(["Id"]);
        (await ValuesAsync(restarted, "SELECT * FROM T")).ShouldBe([7]);
        (await ValuesAsync(restarted, "SELECT Id FROM V")).ShouldBe([7]);
        string restore = replace ? drop + "\n;\n" + original : original;
        var bodies = await ValuesAsync(restarted, rolledBackBodies);
        if (secondView) { bodies.ShouldBe(["DROP VIEW W", restore, removePhone]); }
        else { bodies.ShouldBe([restore, removePhone]); }
        (await ValuesAsync(restarted, "SELECT outcome FROM dbo.__cohesion_changes WHERE id = 'v' ORDER BY position"))
            .ShouldBe(["Applied", "Reapplied", "RolledBack"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should replace a view or SQL function in place while a dependent view still uses it")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildAsync_RollbackUnderDependentView_ShouldRevertWithoutDrop(bool function)
    {
        // Arrange
        string Definition(string column) => function
            ? $"CREATE OR REPLACE FUNCTION fetch_value(p INT) RETURNS INT STABLE RETURN (SELECT {column} FROM T WHERE Id = p)"
            : $"CREATE OR REPLACE VIEW V AS SELECT {column} AS n FROM T";
        void Declare(SqlChangeLogBuilder log, bool newer)
        {
            log.ChangeSet("t").Sql("CREATE TABLE T (Id INT); INSERT INTO T VALUES (7)");
            if (newer)
            { log.ChangeSet("phone").Sql("ALTER TABLE T ADD COLUMN Phone INT; UPDATE T SET Phone = 42").Rollback(removePhone); }
            else { log.AllowRollback(); }
            log.ChangeSet("source").RunOnChange().Sql(Definition(newer ? "Phone" : "Id"))
                .Rollback(function ? "DROP FUNCTION fetch_value(INT)" : "DROP VIEW V");
            log.ChangeSet("w").Sql(function ? "CREATE VIEW W AS SELECT fetch_value(7) AS n" : "CREATE VIEW W AS SELECT n FROM V");
        }
        await using (var first = await ApplyAsync(log => Declare(log, false))) { }
        await using (var newer = await ApplyAsync(log => Declare(log, true)))
        { (await ValuesAsync(newer, "SELECT n FROM W")).ShouldBe([42]); }

        // Act
        await using var older = await ApplyAsync(log => Declare(log, false));

        // Assert
        (await ValuesAsync(older, "SELECT n FROM W")).ShouldBe([7]);
        (await ValuesAsync(older, "SELECT * FROM T")).ShouldBe([7]);
        (await ValuesAsync(older, rolledBackBodies)).ShouldBe([Definition("Id"), removePhone]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should undo two edits of a view separately around another change in the same run")]
    public async Task BuildAsync_RollbackSeparatedEdits_ShouldRecordBothPositionsAndRestoreTheOriginalChecksum()
    {
        // Arrange
        const string original = "CREATE OR REPLACE VIEW V AS SELECT Id FROM items";
        const string second = original + " WHERE Id = 2";
        const string third = original + " WHERE Id = 3";
        static void Declare(SqlChangeLogBuilder log, int release)
        {
            CreateItems(log);
            if (release > 1) { log.ChangeSet("two").Sql("INSERT INTO items VALUES (2)").Rollback("DELETE FROM items WHERE Id = 2"); }
            if (release > 2) { log.ChangeSet("three").Sql("INSERT INTO items VALUES (3)").Rollback("DELETE FROM items WHERE Id = 3"); }
            log.ChangeSet("v").RunOnChange().Sql(release switch { 1 => original, 2 => second, _ => third });
            log.AllowRollback();
        }
        for (int release = 1; release <= 3; release++)
        {
            await using var engine = await ApplyAsync(log => Declare(log, release));
            if (release == 1) { await ExecuteAsync(engine, "INSERT INTO items VALUES (1)"); }
        }

        // Act
        await using (var older = await ApplyAsync(log => Declare(log, 1)))
        {
            (await ValuesAsync(older, rolledBackBodies)).ShouldBe(
                [second, "DELETE FROM items WHERE Id = 3", original, "DELETE FROM items WHERE Id = 2"]);
        }
        await using var restarted = await Builder().AddDatabase("app", db => db.Scripts((_, receipts, _) =>
        {
            receipts.Single(r => r.Name == "cl1.4.revert.6.v").IsComplete.ShouldBeTrue();
            receipts.Single(r => r.Name == "cl1.4.revert.4.v").IsComplete.ShouldBeTrue();
            return new([]);
        }).ChangeLog(log => Declare(log, 1))).BuildAsync(CancellationToken.None);

        // Assert
        (await ValuesAsync(restarted, "SELECT Id FROM V")).ShouldBe([1]);
        (await ValuesAsync(restarted, recordedIds)).ShouldBe(["items", "v", "two", "v", "three", "v", "v", "three", "v", "two"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should drop a view edited three times in a row once with its newest stored rollback SQL")]
    public async Task BuildAsync_RollbackAdjacentEdits_ShouldUseOneStepAtTheFirstPosition()
    {
        // Arrange
        for (int edit = 0; edit <= 3; edit++)
        {
            await using var engine = await ApplyAsync(log =>
            {
                CreateItems(log);
                var view = log.ChangeSet("v").RunOnChange().Sql($"CREATE OR REPLACE VIEW V AS SELECT Id FROM items WHERE Id = {edit}");
                if (edit < 3) { view.Rollback($"DROP VIEW V -- edit {edit}"); }
            });
        }

        // Act
        await using (var older = await ApplyAsync(log =>
        {
            CreateItems(log);
            log.AllowRollback();
        })) { }
        await using var restarted = await Builder().AddDatabase("app", db => db.Scripts((_, receipts, _) =>
        {
            receipts.Single(r => r.Name == "cl1.5.undo.2.v").IsComplete.ShouldBeTrue();
            return new([]);
        }).ChangeLog(CreateItems)).BuildAsync(CancellationToken.None);

        // Assert
        (await ValuesAsync(restarted, viewColumns)).ShouldBeEmpty();
        (await ValuesAsync(restarted, rolledBackBodies)).ShouldBe(["DROP VIEW V -- edit 2"]);
        (await ValuesAsync(restarted, outcomes)).ShouldBe(["Applied", "Applied", "Reapplied", "Reapplied", "Reapplied", "RolledBack"]);
    }
}
