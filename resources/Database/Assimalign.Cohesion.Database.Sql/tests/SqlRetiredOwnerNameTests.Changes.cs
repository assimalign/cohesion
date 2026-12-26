using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlRetiredOwnerNameTests
{
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Retired owner names: columns dropped and added after the replacement follow the present description")]
    [InlineData(truncate)]
    [InlineData(rewrite)]
    public async Task ExecuteAsync_ColumnsChangedAfterReplacement_ShouldFollowPresentDescription(string kind)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = SqlDatabaseEngine.Create("retired-column-changes", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var writer = await database.CreateSessionAsync(timeout.Token);
        await using var reader = await database.CreateSessionAsync(timeout.Token);
        await SeedAsync(writer, timeout.Token);
        await ExecAsync(writer, "CREATE INDEX t_n ON t (n)", timeout.Token);
        await using var snapshot = await reader.BeginTransactionAsync(timeout.Token);
        await ChangeRowsAsync(writer, timeout.Token);

        // Act: the new column a takes a dropped column's name.
        await ReplaceAsync(database, writer, kind, "t", timeout.Token);
        await ExecAsync(writer, "DROP INDEX t_n ON t", timeout.Token);
        await ExecAsync(writer, "ALTER TABLE t DROP COLUMN n", timeout.Token);
        await ExecAsync(writer, "ALTER TABLE t ADD COLUMN c INT DEFAULT 5", timeout.Token);
        await ExecAsync(writer, "ALTER TABLE t ADD COLUMN e INT", timeout.Token);
        await ExecAsync(writer, "ALTER TABLE t DROP COLUMN a", timeout.Token);
        await ExecAsync(writer, "ALTER TABLE t ADD COLUMN a TEXT DEFAULT 'new'", timeout.Token);
        await ExecAsync(writer, "ALTER TABLE t RENAME TO u", timeout.Token);

        // Assert
        (await TextAsync(reader, "SELECT * FROM u ORDER BY id", timeout.Token)).ShouldBe(["1,5,,new", "2,5,,new", "3,5,,new"]);
        (await TextAsync(reader, "SELECT id FROM u WHERE c = 5 AND e IS NULL AND a = 'new' AND id > 1 ORDER BY id", timeout.Token))
            .ShouldBe(["2", "3"]);
        (await TextAsync(writer, "SELECT * FROM u ORDER BY id", timeout.Token)).ShouldBe(kind == truncate
            ? [] : ["1,5,,new", "2,5,,new", "4,5,,new"]);
        (await CodeAsync(reader, "SELECT n FROM u", timeout.Token)).ShouldBe("CS01015");
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Retired owner names: a table dropped after its replacement is unknown to the older snapshot")]
    [InlineData(truncate, false)]
    [InlineData(rewrite, false)]
    [InlineData(truncate, true)]
    public async Task ExecuteAsync_DroppedAfterReplacement_ShouldBeUnknown(string kind, bool recreate)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = SqlDatabaseEngine.Create("retired-dropped", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var writer = await database.CreateSessionAsync(timeout.Token);
        await using var reader = await database.CreateSessionAsync(timeout.Token);
        await SeedAsync(writer, timeout.Token);
        await using var snapshot = await reader.BeginTransactionAsync(timeout.Token);

        // Act
        await ReplaceAsync(database, writer, kind, "t", timeout.Token);
        await ExecAsync(writer, "DROP TABLE t", timeout.Token);
        if (recreate) { await ExecAsync(writer, "CREATE TABLE t (id INT PRIMARY KEY, a INT, n INT)", timeout.Token); }

        // Assert
        (await TextAsync(reader, "SELECT id FROM o ORDER BY id", timeout.Token)).ShouldBe(["1", "2", "3"]);
        if (recreate) { (await TextAsync(reader, "SELECT * FROM t", timeout.Token)).ShouldBeEmpty(); }
        else { (await CodeAsync(reader, "SELECT id FROM t", timeout.Token)).ShouldBe("CS01014"); }
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Retired owner names: each snapshot reads the owner it predates across several replacements and renames")]
    public async Task ExecuteAsync_SeveralReplacementsWithRenames_ShouldReadEachSnapshotsOwner()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = SqlDatabaseEngine.Create("retired-chain", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var writer = await database.CreateSessionAsync(timeout.Token);
        await using var first = await database.CreateSessionAsync(timeout.Token);
        await using var second = await database.CreateSessionAsync(timeout.Token);
        await using var third = await database.CreateSessionAsync(timeout.Token);
        await SeedAsync(writer, timeout.Token);
        await ExecAsync(writer, "CREATE INDEX t_a ON t (a)", timeout.Token);
        await using var firstSnapshot = await first.BeginTransactionAsync(timeout.Token);

        // Act: TRUNCATE, rename, a row, a column added, then a rewrite, another rename and a
        // column rename, with a snapshot taken between each replacement.
        await ExecAsync(writer, "TRUNCATE t", timeout.Token);
        await ExecAsync(writer, "ALTER TABLE t RENAME TO u", timeout.Token);
        await ExecAsync(writer, "ALTER TABLE u ADD COLUMN c INT DEFAULT 7", timeout.Token);
        await ExecAsync(writer, "INSERT INTO u VALUES (5,50,500,8), (6,60,600,9)", timeout.Token);
        await using var secondSnapshot = await second.BeginTransactionAsync(timeout.Token);
        await ExecAsync(writer, "DELETE FROM u WHERE id = 6", timeout.Token);
        await database.RewriteTableAsync("dbo", "u", timeout.Token);
        await ExecAsync(writer, "ALTER TABLE u RENAME TO w", timeout.Token);
        await ExecAsync(writer, "ALTER TABLE w RENAME COLUMN a TO b", timeout.Token);
        await using var thirdSnapshot = await third.BeginTransactionAsync(timeout.Token);
        await ExecAsync(writer, "TRUNCATE w", timeout.Token);

        // Assert
        (await TextAsync(first, "SELECT id, b, c FROM w ORDER BY id", timeout.Token)).ShouldBe(["1,10,7", "2,20,7", "3,30,7"]);
        (await TextAsync(first, "SELECT id FROM w WHERE b BETWEEN 15 AND 35", timeout.Token)).Order().ShouldBe(["2", "3"]);
        first.LastStatementMetrics.ShouldNotBeNull().AccessPath.ShouldBe("seek:t_a");
        (await TextAsync(second, "SELECT id, b, c FROM w ORDER BY id", timeout.Token)).ShouldBe(["5,50,8", "6,60,9"]);
        (await TextAsync(second, "SELECT id FROM w WHERE b = 60", timeout.Token)).ShouldBe(["6"]);
        (await TextAsync(third, "SELECT id, b, c FROM w ORDER BY id", timeout.Token)).ShouldBe(["5,50,8"]);
        (await TextAsync(writer, "SELECT * FROM w", timeout.Token)).ShouldBeEmpty();
        (await CodeAsync(first, "SELECT id FROM u", timeout.Token)).ShouldBe("CS01014");
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Retired owner names: a partial index whose predicate column was renamed is not used")]
    [InlineData(truncate)]
    [InlineData(rewrite)]
    public async Task ExecuteAsync_PartialIndexPredicateRenamed_ShouldNotUseIndex(string kind)
    {
        // Arrange: the predicate names n. After n becomes m and a takes the name n, the stored
        // predicate text would read the column that was a.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = SqlDatabaseEngine.Create("retired-partial", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var writer = await database.CreateSessionAsync(timeout.Token);
        await using var reader = await database.CreateSessionAsync(timeout.Token);
        await ExecAsync(writer, "CREATE TABLE t (id INT PRIMARY KEY, a INT, n INT)", timeout.Token);
        await ExecAsync(writer, "INSERT INTO t VALUES (1, 500, 100), (2, 20, 200), (3, 30, 300)", timeout.Token);
        await ExecAsync(writer, "CREATE INDEX t_n ON t (n) WHERE n > 150", timeout.Token);
        await using var snapshot = await reader.BeginTransactionAsync(timeout.Token);

        // Act
        await ReplaceAsync(database, writer, kind, "t", timeout.Token);
        await ExecAsync(writer, "ALTER TABLE t RENAME COLUMN n TO m", timeout.Token);
        await ExecAsync(writer, "ALTER TABLE t RENAME COLUMN a TO n", timeout.Token);

        // Assert
        (await TextAsync(reader, "SELECT id FROM t WHERE n > 150", timeout.Token)).ShouldBe(["1"]);
        reader.LastStatementMetrics.ShouldNotBeNull().AccessPath.ShouldBe("scan");
        (await TextAsync(reader, "SELECT id FROM t WHERE m > 150", timeout.Token)).Order().ShouldBe(["2", "3"]);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Retired owner names: RESTART IDENTITY leaves the older snapshot's identity values")]
    public async Task ExecuteAsync_RestartIdentityAndRename_ShouldReadOldIdentityValues()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = SqlDatabaseEngine.Create("retired-identity", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var writer = await database.CreateSessionAsync(timeout.Token);
        await using var reader = await database.CreateSessionAsync(timeout.Token);
        await ExecAsync(writer, "CREATE TABLE t (id INT GENERATED ALWAYS AS IDENTITY PRIMARY KEY, a INT)", timeout.Token);
        await ExecAsync(writer, "INSERT INTO t (a) VALUES (10),(20),(30)", timeout.Token);
        await using var snapshot = await reader.BeginTransactionAsync(timeout.Token);

        // Act
        await ExecAsync(writer, "TRUNCATE t RESTART IDENTITY", timeout.Token);
        await ExecAsync(writer, "ALTER TABLE t RENAME TO u", timeout.Token);
        await ExecAsync(writer, "INSERT INTO u (a) VALUES (99)", timeout.Token);

        // Assert
        (await TextAsync(reader, "SELECT id, a FROM u ORDER BY id", timeout.Token)).ShouldBe(["1,10", "2,20", "3,30"]);
        (await TextAsync(writer, "SELECT id, a FROM u", timeout.Token)).ShouldBe(["1,99"]);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Retired owner names: a column the rewrite made is not known to an older snapshot")]
    [InlineData("ALTER TABLE t ADD COLUMN k INT GENERATED BY DEFAULT AS IDENTITY", false)]
    [InlineData("ALTER TABLE t ADD COLUMN k INT GENERATED BY DEFAULT AS IDENTITY", true)]
    [InlineData("ALTER TABLE t ADD COLUMN k INT GENERATED ALWAYS AS (a + 1) STORED", false)]
    [InlineData("ALTER TABLE t ADD COLUMN k INT GENERATED ALWAYS AS (a + 1) STORED", true)]
    public async Task ExecuteAsync_RewriteAddedColumn_ShouldBeUnknownToOlderSnapshot(string addition, bool rename)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = SqlDatabaseEngine.Create("retired-rewrite-column", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var writer = await database.CreateSessionAsync(timeout.Token);
        await using var reader = await database.CreateSessionAsync(timeout.Token);
        await SeedAsync(writer, timeout.Token);
        await using var snapshot = await reader.BeginTransactionAsync(timeout.Token);
        await ChangeRowsAsync(writer, timeout.Token);

        // Act
        await ExecAsync(writer, addition, timeout.Token);
        if (rename) { await ExecAsync(writer, "ALTER TABLE t RENAME TO u", timeout.Token); }
        string name = rename ? "u" : "t";

        // Assert: the star leaves the column out, other columns read the old rows and a
        // statement that names the column does not bind.
        (await TextAsync(reader, $"SELECT * FROM {name} ORDER BY id", timeout.Token)).ShouldBe(["1,10,100", "2,20,200", "3,30,300"]);
        (await TextAsync(reader, $"SELECT a FROM {name} WHERE id >= 2 ORDER BY id", timeout.Token)).ShouldBe(["20", "30"]);
        (await TextAsync(writer, $"SELECT id, k IS NOT NULL FROM {name} ORDER BY id", timeout.Token)).ShouldBe(["1,True", "2,True", "4,True"]);
        (await CodeAsync(reader, $"SELECT k FROM {name}", timeout.Token)).ShouldBe("CS01015");
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Retired owner names: a virtual column is known to an older snapshot only when it was added before a column the rewrite made")]
    public async Task ExecuteAsync_VirtualColumnBesideRewriteAddedColumn_ShouldBeUnknownWhenAddedAfterIt()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = SqlDatabaseEngine.Create("retired-virtual-column", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var writer = await database.CreateSessionAsync(timeout.Token);
        await using var reader = await database.CreateSessionAsync(timeout.Token);
        await SeedAsync(writer, timeout.Token);
        await using var snapshot = await reader.BeginTransactionAsync(timeout.Token);
        await ChangeRowsAsync(writer, timeout.Token);

        // Act
        await ExecAsync(writer, "ALTER TABLE t ADD COLUMN early INT GENERATED ALWAYS AS (a * 2) VIRTUAL", timeout.Token);
        await ExecAsync(writer, "ALTER TABLE t ADD COLUMN k INT GENERATED BY DEFAULT AS IDENTITY", timeout.Token);
        await ExecAsync(writer, "ALTER TABLE t ADD COLUMN late INT GENERATED ALWAYS AS (k * 2) VIRTUAL", timeout.Token);

        // Assert
        (await TextAsync(reader, "SELECT * FROM t ORDER BY id", timeout.Token)).ShouldBe(["1,10,100,20", "2,20,200,40", "3,30,300,60"]);
        (await TextAsync(reader, "SELECT early FROM t WHERE early >= 40 ORDER BY id", timeout.Token)).ShouldBe(["40", "60"]);
        (await TextAsync(writer, "SELECT id, early, late = k * 2 FROM t ORDER BY id", timeout.Token)).ShouldBe(["1,20,True", "2,40,True", "4,80,True"]);
        (await CodeAsync(reader, "SELECT late FROM t", timeout.Token)).ShouldBe("CS01015");
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Retired owner names: a table without a column the older snapshot knows is unknown to it")]
    public async Task ExecuteAsync_NoKnownColumnLeft_ShouldBeUnknownToOlderSnapshot()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = SqlDatabaseEngine.Create("retired-no-column", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var writer = await database.CreateSessionAsync(timeout.Token);
        await using var reader = await database.CreateSessionAsync(timeout.Token);
        await ExecAsync(writer, "CREATE TABLE single (a INT)", timeout.Token);
        await ExecAsync(writer, "INSERT INTO single VALUES (1),(2)", timeout.Token);
        await using var snapshot = await reader.BeginTransactionAsync(timeout.Token);

        // Act
        await ExecAsync(writer, "ALTER TABLE single ADD COLUMN k INT GENERATED BY DEFAULT AS IDENTITY", timeout.Token);
        await ExecAsync(writer, "ALTER TABLE single DROP COLUMN a", timeout.Token);

        // Assert
        (await CodeAsync(reader, "SELECT COUNT(*) FROM single", timeout.Token)).ShouldBe("CS01014");
        (await TextAsync(writer, "SELECT COUNT(*) FROM single", timeout.Token)).ShouldBe(["2"]);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Retired owner names: an older snapshot reads the stored type after ALTER TYPE and a column rename")]
    public async Task ExecuteAsync_AlterTypeAndRename_ShouldReadStoredType()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = SqlDatabaseEngine.Create("retired-alter-type", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var writer = await database.CreateSessionAsync(timeout.Token);
        await using var reader = await database.CreateSessionAsync(timeout.Token);
        await SeedAsync(writer, timeout.Token);
        await ExecAsync(writer, "CREATE INDEX t_a ON t (a)", timeout.Token);
        await using var snapshot = await reader.BeginTransactionAsync(timeout.Token);
        await ChangeRowsAsync(writer, timeout.Token);

        // Act
        await ExecAsync(writer, "ALTER TABLE t ALTER a TYPE BIGINT", timeout.Token);
        await ExecAsync(writer, "ALTER TABLE t RENAME COLUMN a TO b", timeout.Token);

        // Assert
        await using (var result = (DatabaseResultSet)await reader.ExecuteAsync("SELECT b FROM t ORDER BY id", cancellationToken: timeout.Token))
        {
            await foreach (var row in result.GetRowsAsync(timeout.Token)) { row.GetValue(0).ShouldBeOfType<int>(); }
        }
        (await TextAsync(reader, "SELECT id FROM t WHERE b BETWEEN 15 AND 35 ORDER BY id", timeout.Token)).ShouldBe(["2", "3"]);
        await using (var result = (DatabaseResultSet)await writer.ExecuteAsync("SELECT b FROM t", cancellationToken: timeout.Token))
        {
            await foreach (var row in result.GetRowsAsync(timeout.Token)) { row.GetValue(0).ShouldBeOfType<long>(); }
        }
    }
}
