using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Reads over a table most of whose versions the reader's snapshot hides (#1524): the stamps decide
/// before a value is decoded, so a statement decodes the versions it can see and no others, and
/// what it still checks of a hidden version is what names it.
/// </summary>
[Collection("SQL bounded execution allocation")]
public sealed class SqlHiddenVersionTests
{
    private const int rows = 200;
    private const int updates = 9;

    private readonly ITestOutputHelper _output;

    public SqlHiddenVersionTests(ITestOutputHelper output)
    {
        _output = output;
    }

    /// <summary>
    /// What a test does to a stored version.
    /// </summary>
    public enum VersionDamage
    {
        /// <summary>
        /// The first column's type tag is no type at all.
        /// </summary>
        Value,

        /// <summary>
        /// The object id's type tag is no type at all.
        /// </summary>
        TypeTag,

        /// <summary>
        /// The object id names another object.
        /// </summary>
        ObjectId,

        /// <summary>
        /// The record ends inside its object id.
        /// </summary>
        ShortPrefix,

        /// <summary>
        /// The record is shorter than its stamps.
        /// </summary>
        ShortStamps,
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Hidden versions: Should decode only the versions a statement sees")]
    [InlineData("SELECT id, val, label FROM t")]
    [InlineData("SELECT COUNT(*) FROM t", 3, 0)]
    [InlineData("SELECT a.id FROM t a JOIN one ON one.id = a.val")]
    [InlineData("UPDATE t SET val = val + 1 WHERE val < 0")]
    [InlineData("DELETE FROM t WHERE val < 0")]
    [InlineData("UPDATE t SET val = one.id FROM one WHERE one.id = t.val AND t.id < 0", 5)]
    [InlineData("MERGE INTO t USING one ON one.id = t.val WHEN MATCHED THEN DELETE", 5)]
    [InlineData("ALTER TABLE t ADD CONSTRAINT positive CHECK (id > 0)")]
    [InlineData("ALTER TABLE t ALTER COLUMN val TYPE BIGINT")]
    [InlineData("CREATE INDEX words ON t USING FULLTEXT(label)")]
    public async Task ExecuteAsync_MostVersionsHidden_ShouldDecodeOnlyTheVisibleOnes(string sql, int width = 3, int expected = rows)
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await SeedAsync(session);
        await session.ExecuteAsync("CREATE TABLE one (id INT NOT NULL)");
        await session.ExecuteAsync("INSERT INTO one VALUES (-5)");
        CountVersions(database).ShouldBe(rows * (updates + 1));

        // Act: a row of the other table has one value. A target has two extra cells.
        int decoded = await CountDecodedAsync(width, () => session.ExecuteAsync(sql).AsTask());

        // Assert: a count of all rows reads the stamps alone.
        _output.WriteLine($"{sql}: {decoded} of {rows * (updates + 1)} versions decoded");
        decoded.ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Hidden versions: Should decode only the versions an old snapshot sees, between updates and purges of the others")]
    public async Task ExecuteAsync_OldSnapshotBetweenPurges_ShouldReadItsOwnVersions()
    {
        // Arrange: the old snapshot sees the values of the third update.
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await using var old = await database.CreateSessionAsync();
        await SeedAsync(session, updates: 3);
        await using var transaction = await old.BeginTransactionAsync(IsolationLevel.Snapshot);
        var expected = await SqlPartialIndexTests.Rows(old, "SELECT id, val, label FROM t ORDER BY id");
        expected.Length.ShouldBe(rows);
        expected.ShouldAllBe(row => Equals(row[1], (int)row[0]! + 3));
        long examined = 0;
        long reclaimed = 0;

        for (int round = 0; round < 6; round++)
        {
            // Act: the purge takes the three versions below the snapshot in the first round and
            // the ones above it that nobody sees stay until the snapshot ends.
            await session.ExecuteAsync("UPDATE t SET val = val + 1, label = label || 'x'");
            reclaimed += database.Coordinator.RunVersionPurgePass(CancellationToken.None);
            object?[][] read = [];
            int decoded = await CountDecodedAsync(3, async () => read = await SqlPartialIndexTests.Rows(old, "SELECT id, val, label FROM t ORDER BY id"));

            // Assert
            decoded.ShouldBe(rows);
            read.Select(row => string.Join('|', row)).ShouldBe(expected.Select(row => string.Join('|', row)));
            var metrics = old.LastStatementMetrics.ShouldNotBeNull();
            examined = metrics.RecordsExamined;
            metrics.BaseRowsFetched.ShouldBe(examined);
        }

        reclaimed.ShouldBeGreaterThanOrEqualTo(3 * rows);
        examined.ShouldBe(CountVersions(database));
        examined.ShouldBeGreaterThan(rows);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Hidden versions: Should allocate for the versions a statement sees")]
    [InlineData("SELECT COUNT(*) FROM t")]
    [InlineData("SELECT id, label FROM t WHERE val = 100")]
    [InlineData("UPDATE t SET label = 'changed' WHERE val < 0")]
    public async Task ExecuteAsync_MostVersionsHidden_ShouldAllocateLikeATableWithoutThem(string sql)
    {
        // Arrange
        await using var engine = CreateEngine();
        await using var clean = await (await engine.CreateDatabaseAsync("clean")).CreateSessionAsync();
        await using var crowded = await (await engine.CreateDatabaseAsync("crowded")).CreateSessionAsync();
        await SeedAsync(clean, updates: 0);
        await SeedAsync(crowded);

        // Act
        long expected = Measure(clean, sql);
        long actual = Measure(crowded, sql);

        // Assert: nine of ten versions are hidden, and decoding them would allocate ten times as much.
        _output.WriteLine($"{sql}: {expected:N0} bytes without hidden versions, {actual:N0} with them");
        actual.ShouldBeLessThan(expected * 3 / 2);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Hidden versions: Should report a hidden version whose first bytes do not name the table's row")]
    [InlineData(VersionDamage.TypeTag)]
    [InlineData(VersionDamage.ObjectId)]
    [InlineData(VersionDamage.ShortPrefix)]
    [InlineData(VersionDamage.ShortStamps)]
    public async Task ExecuteAsync_HiddenVersionWithDamagedPrefix_ShouldFailWithCorruption(VersionDamage damage)
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await SeedAsync(session, updates: 1);
        var damaged = Damage(database, id: 7, val: 7, damage);

        // Act
        var scan = await Should.ThrowAsync<DatabaseCorruptionException>(() => SqlPartialIndexTests.Rows(session, "SELECT id FROM t"));
        var update = await Should.ThrowAsync<DatabaseCorruptionException>(() => session.ExecuteAsync("UPDATE t SET val = 0 WHERE id = 1").AsTask());
        var copy = await Should.ThrowAsync<DatabaseCorruptionException>(() => session.CopyToAsync("COPY t TO STDOUT", new MemoryStream()).AsTask());

        // Assert
        foreach (var failure in new[] { scan, update, copy })
        {
            failure.PageId.ShouldBe(damaged.PageId);
            failure.InnerException.ShouldBeOfType<StorageCorruptionException>().SlotIndex.ShouldBe(damaged.SlotIndex);
        }
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Hidden versions: Should report a damaged value to the statements that read the version")]
    public async Task ExecuteAsync_HiddenVersionWithDamagedValue_ShouldFailOnlyWhereItIsRead()
    {
        // Arrange: the old snapshot sees the damaged version and every later one does not.
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await using var old = await database.CreateSessionAsync();
        await SeedAsync(session, updates: 0);
        await using var transaction = await old.BeginTransactionAsync(IsolationLevel.Snapshot);
        (await SqlPartialIndexTests.Rows(old, "SELECT COUNT(*) FROM t")).Single()[0].ShouldBe((long)rows);
        await session.ExecuteAsync("UPDATE t SET val = val + 1");
        var damaged = Damage(database, id: 7, val: 7, VersionDamage.Value);

        // Act
        var visible = await SqlPartialIndexTests.Rows(session, "SELECT id, val FROM t ORDER BY id");
        var written = await session.ExecuteAsync("UPDATE t SET label = 'kept' WHERE val = 8");
        var read = await Should.ThrowAsync<DatabaseCorruptionException>(() => SqlPartialIndexTests.Rows(old, "SELECT id FROM t"));
        var build = await Should.ThrowAsync<DatabaseCorruptionException>(() => session.ExecuteAsync("CREATE INDEX ix ON t (val)").AsTask());

        // Assert: an index carries every version, so its build reads the damaged one as well.
        visible.Length.ShouldBe(rows);
        visible[6].ShouldBe([7, 8]);
        written.AffectedCount.ShouldBe(1);
        read.PageId.ShouldBe(damaged.PageId);
        build.PageId.ShouldBe(damaged.PageId);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Hidden versions: Should decode no row that an index entry leads to and its own stamps hide")]
    [InlineData("SELECT label FROM t WHERE id = 7", "seek:ids")]
    [InlineData("SELECT label FROM t WHERE id = 7 FOR UPDATE", "seek:ids", 5)]
    [InlineData("SELECT label FROM t WHERE to_tsvector(label) @@ to_tsquery('seventh')", "fulltext:words")]
    public async Task ExecuteAsync_HiddenRowBehindItsIndexEntry_ShouldDecodeNoRow(string sql, string accessPath, int width = 3)
    {
        // Arrange: the entries keep their own stamps. A row of a later transaction that took the
        // slot between the read of the entry and the read of the row looks like this one.
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await SeedAsync(session, updates: 0);
        await session.ExecuteAsync("UPDATE t SET label = 'the seventh' WHERE id = 7");
        await session.ExecuteAsync("CREATE INDEX ids ON t (id)");
        await session.ExecuteAsync("CREATE INDEX words ON t USING FULLTEXT(label)");
        object?[][] before = [];
        object?[][] after = [];
        int decodedBefore = await CountDecodedAsync(width, async () => before = await SqlPartialIndexTests.Rows(session, sql));
        session.LastStatementMetrics.ShouldNotBeNull().AccessPath.ShouldBe(accessPath);
        Rewrite(database, id: 7, val: 7, static record => SqlRowCodec.WithDeleter(record, SqlRowCodec.ReadStamps(record).Writer));

        // Act
        int decodedAfter = await CountDecodedAsync(width, async () => after = await SqlPartialIndexTests.Rows(session, sql));

        // Assert
        before.Single().ShouldBe(["the seventh"]);
        decodedBefore.ShouldBe(1);
        after.ShouldBeEmpty();
        decodedAfter.ShouldBe(0);
        session.LastStatementMetrics.ShouldNotBeNull().AccessPath.ShouldBe(accessPath);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Hidden versions: Should let a foreign key find a committed row that the snapshot of the transaction hides")]
    [InlineData("DELETE FROM parent WHERE id = 1")]
    [InlineData("UPDATE parent SET id = 3 WHERE id = 1")]
    public async Task ExecuteAsync_ParentChangedUnderOldSnapshot_ShouldFindTheNewerChild(string sql)
    {
        // Arrange: no index leads to the child, so the check scans its table.
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await using var old = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE parent (id INT PRIMARY KEY)");
        await session.ExecuteAsync("CREATE TABLE child (id INT PRIMARY KEY, parent INT REFERENCES parent(id))");
        await session.ExecuteAsync("INSERT INTO parent VALUES (1), (2)");
        await using var transaction = await old.BeginTransactionAsync(IsolationLevel.Snapshot);
        await SqlPartialIndexTests.Rows(old, "SELECT id FROM child");
        await session.ExecuteAsync("INSERT INTO child VALUES (10, 1)");
        var seen = await SqlPartialIndexTests.Rows(old, "SELECT id FROM child");

        // Act
        var failure = await Record.ExceptionAsync(() => old.ExecuteAsync(sql).AsTask());

        // Assert
        seen.ShouldBeEmpty();
        failure.ShouldBeOfType<SqlConstraintViolationException>().Diagnostics.Single().Code.ShouldBe("CS03039");
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Hidden versions: Should answer ON CONFLICT DO NOTHING without decoding the row")]
    public async Task ExecuteAsync_OnConflictDoNothing_ShouldDecodeNoRow()
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await using var old = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE u (id INT PRIMARY KEY, val INT)");
        await session.ExecuteAsync("INSERT INTO u VALUES (1, 10), (2, 20)");
        await using var transaction = await old.BeginTransactionAsync(IsolationLevel.Snapshot);
        await SqlPartialIndexTests.Rows(old, "SELECT * FROM u");
        await session.ExecuteAsync("INSERT INTO u VALUES (4, 40)");

        // Act
        DatabaseResult? nothing = null;
        int skipped = await CountDecodedAsync(2, async () => nothing = await session.ExecuteAsync("INSERT INTO u VALUES (1, 0), (2, 0), (3, 30) ON CONFLICT (id) DO NOTHING"));
        int updated = await CountDecodedAsync(2, () => session.ExecuteAsync("INSERT INTO u VALUES (1, 11) ON CONFLICT (id) DO UPDATE SET val = EXCLUDED.val").AsTask());
        Exception? conflict = null;
        int refused = await CountDecodedAsync(2, async () => conflict = await Record.ExceptionAsync(() => old.ExecuteAsync("INSERT INTO u VALUES (4, 0) ON CONFLICT (id) DO NOTHING").AsTask()));

        // Assert: the newer row 4 is a conflict for the old snapshot, told from its writer alone.
        nothing.ShouldNotBeNull().AffectedCount.ShouldBe(1);
        skipped.ShouldBe(0);
        updated.ShouldBe(1);
        conflict.ShouldBeOfType<DatabaseTransactionAbortedException>();
        refused.ShouldBe(0);
        (await SqlPartialIndexTests.Rows(session, "SELECT id, val FROM u ORDER BY id")).Select(row => $"{row[0]}={row[1]}")
            .ShouldBe(["1=11", "2=20", "3=30", "4=40"]);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Hidden versions: Should stop at a cancellation among versions that the scan does not return")]
    public async Task ExecuteAsync_CanceledAmongHiddenVersions_ShouldStop()
    {
        // Arrange: the row the statement sees is stored first and only hidden versions follow it.
        // The condition refuses that row, so nothing between it and them reads the token.
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await using var writer = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t (id INT, val INT, label VARCHAR(40))");
        await session.ExecuteAsync("INSERT INTO t VALUES (0, 0, 'first')");
        await using var transaction = await writer.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await writer.ExecuteAsync($"INSERT INTO t SELECT g, g, 'hidden' FROM generate_series(1, {rows}) AS g");
        using var cancellation = new CancellationTokenSource();
        SqlPlanExecutor.RowDecoded = _ => cancellation.Cancel();

        // Act
        Exception? failure;
        try { failure = await Record.ExceptionAsync(() => session.ExecuteAsync("SELECT id FROM t WHERE id < 0", cancellationToken: cancellation.Token).AsTask()); }
        finally { SqlPlanExecutor.RowDecoded = null; }

        // Assert
        failure.ShouldNotBeNull().ShouldBeAssignableTo<OperationCanceledException>();
        session.LastStatementMetrics.ShouldNotBeNull().RecordsExamined.ShouldBe(1);
    }

    private static SqlDatabaseEngine CreateEngine()
        => SqlDatabaseEngine.Create("hidden", new SqlDatabaseEngineOptions
        {
            CheckpointInterval = TimeSpan.FromHours(1),
            MaintenanceInterval = TimeSpan.FromHours(1),
        });

    /// <summary>
    /// Fills the table and updates every row a number of times, which leaves as many hidden
    /// versions of each: the maintenance pass that would take them does not run.
    /// </summary>
    private static async Task SeedAsync(SqlDatabaseSession session, int updates = updates)
    {
        await session.ExecuteAsync("CREATE TABLE t (id INT NOT NULL, val INT NOT NULL, label VARCHAR(40))");
        await session.ExecuteAsync($"INSERT INTO t SELECT g, g, 'the label of row ' || CAST(g AS VARCHAR(10)) FROM generate_series(1, {rows}) AS g");
        for (int update = 0; update < updates; update++)
        {
            await session.ExecuteAsync("UPDATE t SET val = val + 1");
        }
    }

    private static async Task<int> CountDecodedAsync(int width, Func<Task> action)
    {
        int decoded = 0;
        SqlPlanExecutor.RowDecoded = values =>
        {
            if (values.Length == width) { Interlocked.Increment(ref decoded); }
        };
        try { await action(); }
        finally { SqlPlanExecutor.RowDecoded = null; }

        return decoded;
    }

    private static long Measure(SqlDatabaseSession session, string sql)
    {
        var request = SqlQueryRequest.FromSql(sql);
        long minimum = long.MaxValue;
        for (int round = 0; round < 5; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            var pending = session.ExecuteAsync(request, CancellationToken.None);
            pending.IsCompletedSuccessfully.ShouldBeTrue();
            if (pending.Result is DatabaseResultSet set) { set.DisposeAsync().IsCompletedSuccessfully.ShouldBeTrue(); }
            minimum = Math.Min(minimum, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        return minimum;
    }

    private static SqlCatalogTable Table(SqlDatabase database)
    {
        database.Catalog.TryGetTable("dbo", "t", out var table).ShouldBeTrue();
        return table;
    }

    private static int CountVersions(SqlDatabase database)
    {
        using var iterator = database.DataStorage.GetUnitIterator(Table(database).ObjectId);
        int count = 0;
        while (iterator.MoveNext())
        {
            count++;
        }

        return count;
    }

    /// <summary>
    /// Damages the stored version of a row that holds a value, in a committed bracket.
    /// </summary>
    private static (PageId PageId, int SlotIndex) Damage(SqlDatabase database, int id, int val, VersionDamage damage)
        => Rewrite(database, id, val, record =>
        {
            record[SqlRowCodec.VersionPrefixSize].ShouldBe((byte)DatabaseType.Int32);
            switch (damage)
            {
                case VersionDamage.Value: record[SqlRowCodec.VersionPrefixSize] = 0xEE; break;
                case VersionDamage.TypeTag: record[SqlRowCodec.StampHeaderSize] = 0xEE; break;
                case VersionDamage.ObjectId: record[SqlRowCodec.VersionPrefixSize - 1] ^= 1; break;
                case VersionDamage.ShortPrefix: record = record[..(SqlRowCodec.VersionPrefixSize - 1)]; break;
                case VersionDamage.ShortStamps: record = record[..(SqlRowCodec.StampHeaderSize - 1)]; break;
            }

            return record;
        });

    /// <summary>
    /// Replaces the stored bytes of the last version of a row that holds a value, in a committed
    /// bracket and without a change of its index entries.
    /// </summary>
    private static (PageId PageId, int SlotIndex) Rewrite(SqlDatabase database, int id, int val, Func<byte[], byte[]> change)
    {
        var table = Table(database);
        var storage = database.DataStorage;
        (PageId PageId, int SlotIndex, byte[] Record) found = default;
        using (var iterator = storage.GetUnitIterator(table.ObjectId))
        {
            while (iterator.MoveNext())
            {
                var unit = iterator.Current;
                var values = SqlRowCodec.Decode(unit.Data.Span, table, out _, out _, out _);
                if (Equals(values[0], id) && Equals(values[1], val)) { found = (unit.PageId, unit.SlotIndex, unit.Data.ToArray()); }
            }
        }

        byte[] record = change(found.Record.ShouldNotBeNull());
        using var bracket = storage.BeginTransaction();
        storage.UpdateRow(bracket, found.PageId, found.SlotIndex, record);
        bracket.Commit();
        return (found.PageId, found.SlotIndex);
    }
}
