using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Lookups of one row by a complete unique key: the seek of a statement and the parent check of a
/// foreign key. Each takes one descent of the index and one entry, so it has to choose the version
/// the statement sees when the index holds several of the key.
/// </summary>
[Collection("SQL bounded execution allocation")]
public sealed class SqlKeyLookupTests
{
    private readonly ITestOutputHelper _output;

    public SqlKeyLookupTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Key lookup: Should find the version of a key that each snapshot sees")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task ExecuteAsync_VersionsOfOneKey_ShouldAgreeWithTheScan(int seed)
    {
        // Arrange: few keys, so that each soon has versions of committed, aborted and open transactions.
        const int keys = 6;
        var random = new Random(seed);
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var writer = await database.CreateSessionAsync();
        await using var other = await database.CreateSessionAsync();
        await writer.ExecuteAsync("CREATE TABLE t (id INT NOT NULL, val INT, CONSTRAINT pk PRIMARY KEY (id))");
        await writer.ExecuteAsync("CREATE TABLE child (id INT, parent INT REFERENCES t(id))");
        await writer.ExecuteAsync("INSERT INTO t VALUES (0, 0), (2, 0), (4, 0)");
        var readers = new List<SqlDatabaseSession>();
        int found = 0, absent = 0, refused = 0;

        // Act and assert
        for (int round = 0; round < 12; round++)
        {
            var reader = await database.CreateSessionAsync();
            await reader.ExecuteAsync("BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ");
            readers.Add(reader);
            await CheckAsync(reader);
            await writer.ExecuteAsync("BEGIN");
            for (int step = 0; step < 6; step++)
            {
                if (step == 3) { await writer.ExecuteAsync("SAVEPOINT s"); }
                int key = random.Next(keys);
                string change = random.Next(4) switch
                {
                    0 => $"DELETE FROM t WHERE id = {key}",
                    1 => $"UPDATE t SET val = val + 1 WHERE id = {key}",
                    2 => $"UPDATE t SET id = {key} WHERE id = {random.Next(keys)} AND NOT EXISTS (SELECT 1 FROM t AS u WHERE u.id = {key})",
                    _ => $"INSERT INTO t VALUES ({key}, {round * 10 + step}) ON CONFLICT (id) DO NOTHING",
                };
                await writer.ExecuteAsync(change);
                if (step == 5 && random.Next(2) == 0) { await writer.ExecuteAsync("ROLLBACK TO SAVEPOINT s"); }
                await CheckAsync(writer);
                await CheckAsync(other);
            }
            await CheckParentsAsync();
            foreach (var open in readers) { await CheckAsync(open); }
            await writer.ExecuteAsync(random.Next(4) == 0 ? "ROLLBACK" : "COMMIT");
            await CheckAsync(writer);
        }
        found.ShouldBeGreaterThan(200);
        absent.ShouldBeGreaterThan(200);
        refused.ShouldBeGreaterThan(5);
        foreach (var reader in readers) { await reader.DisposeAsync(); }

        async Task CheckAsync(SqlDatabaseSession session)
        {
            for (int key = 0; key < keys; key++)
            {
                var sought = await SqlPartialIndexTests.Rows(session, $"SELECT id, val FROM t WHERE id = {key}");
                session.LastStatementMetrics.ShouldNotBeNull().AccessPath.ShouldBe("seek:pk");
                var scanned = await SqlPartialIndexTests.Rows(session, $"SELECT id, val FROM t WHERE id + 0 = {key}");
                sought.ShouldBe(scanned);
                if (sought.Length == 0) { absent++; } else { found++; }
            }
        }

        async Task CheckParentsAsync()
        {
            for (int key = 0; key < keys; key++)
            {
                bool exists = (await SqlPartialIndexTests.Rows(writer, $"SELECT id FROM t WHERE id + 0 = {key}")).Length == 1;
                await writer.ExecuteAsync("SAVEPOINT parent");
                var failure = await Record.ExceptionAsync(() => writer.ExecuteAsync($"INSERT INTO child VALUES (1, {key})").AsTask());
                await writer.ExecuteAsync("ROLLBACK TO SAVEPOINT parent");
                if (exists) { failure.ShouldBeNull(); continue; }
                failure.ShouldBeOfType<SqlConstraintViolationException>().Diagnostics.Single().Code.ShouldBe("CS03039");
                refused++;
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Key lookup: Should return every row of a key that an old snapshot sees twice")]
    [InlineData("CREATE UNIQUE INDEX uq ON c (id)")]
    [InlineData("CREATE UNIQUE INDEX uq ON c (id DESC)")]
    [InlineData("CREATE UNIQUE INDEX uq ON c (id) WHERE id > 0")]
    [InlineData("ALTER TABLE c ADD CONSTRAINT uq PRIMARY KEY (id)")]
    [InlineData("ALTER TABLE c ADD CONSTRAINT uq UNIQUE (id)")]
    public async Task ExecuteAsync_SnapshotOlderThanTheUniqueIndex_ShouldFindBothRows(string create)
    {
        // Arrange: the rows that share a key go before the index comes, but the snapshot still sees them.
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await using var old = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE c (id INT NOT NULL, name TEXT)");
        await session.ExecuteAsync("CREATE TABLE d (id INT, c INT)");
        await session.ExecuteAsync("INSERT INTO c VALUES (1, 'a'), (1, 'b'), (2, 'c')");
        await session.ExecuteAsync("INSERT INTO d VALUES (10, 1), (20, 2)");
        await old.ExecuteAsync("BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ");
        await old.ExecuteAsync("SELECT * FROM c");
        await session.ExecuteAsync("DELETE FROM c WHERE id = 1");
        await session.ExecuteAsync("INSERT INTO c VALUES (1, 'd')");
        await session.ExecuteAsync(create);

        // Act and assert
        (await SqlPartialIndexTests.Rows(session, "SELECT name FROM c WHERE id = 1")).ShouldHaveSingleItem()[0].ShouldBe("d");
        foreach (var (sought, scanned) in new[]
        {
            ("SELECT name FROM c WHERE id = 1 ORDER BY name", "SELECT name FROM c WHERE id + 0 = 1 ORDER BY name"),
            ("SELECT name FROM c WHERE id = 2", "SELECT name FROM c WHERE id + 0 = 2"),
            ("SELECT id FROM c WHERE id = 1", "SELECT id FROM c WHERE id + 0 = 1"),
            ("SELECT COUNT(*) FROM c WHERE id = 1", "SELECT COUNT(*) FROM c WHERE id + 0 = 1"),
            ("SELECT d.id, c.name FROM d JOIN c ON c.id = d.c WHERE d.id = 10 ORDER BY 2", "SELECT d.id, c.name FROM d JOIN c ON c.id + 0 = d.c WHERE d.id = 10 ORDER BY 2"),
            ("SELECT c.name, d.id FROM c JOIN d ON d.c = c.id WHERE c.id = 1 ORDER BY 1", "SELECT c.name, d.id FROM c JOIN d ON d.c = c.id WHERE c.id + 0 = 1 ORDER BY 1"),
            ("SELECT id, (SELECT COUNT(*) FROM c WHERE c.id = d.c) FROM d ORDER BY id", "SELECT id, (SELECT COUNT(*) FROM c WHERE c.id + 0 = d.c) FROM d ORDER BY id"),
        })
        {
            var expected = await SqlPartialIndexTests.Rows(old, scanned);
            (await SqlPartialIndexTests.Rows(old, sought)).ShouldBe(expected, sought);
        }
        (await SqlPartialIndexTests.Rows(old, "SELECT name FROM c WHERE id = 1 ORDER BY name")).Select(static row => row[0]).ShouldBe(["a", "b"]);
        old.LastStatementMetrics.ShouldNotBeNull().AccessPath.ShouldBe("seek:uq");
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Key lookup: Should return one row of a key that is free while an old snapshot still sees its row")]
    [InlineData(1)]
    [InlineData(40)]
    public async Task ExecuteAsync_KeyInsertedAgainInAnOldSnapshot_ShouldFindOneRow(int freed)
    {
        // Arrange: the places of the rows before key 41 are free, so the refused row stood before or after the old one.
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await using var old = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t (id INT PRIMARY KEY, val INT)");
        await session.ExecuteAsync("INSERT INTO t SELECT g, 0 FROM generate_series(1, 80) AS g");
        await session.ExecuteAsync($"DELETE FROM t WHERE id <= {freed}");
        await old.ExecuteAsync("BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ");
        await old.ExecuteAsync("SELECT COUNT(*) FROM t");
        await session.ExecuteAsync("DELETE FROM t WHERE id = 41");

        // Act
        var conflict = await Record.ExceptionAsync(() => old.ExecuteAsync("INSERT INTO t VALUES (41, 1)").AsTask());
        var sought = await SqlPartialIndexTests.Rows(old, "SELECT id, val FROM t WHERE id = 41 ORDER BY val");
        var scanned = await SqlPartialIndexTests.Rows(old, "SELECT id, val FROM t WHERE id + 0 = 41 ORDER BY val");
        await old.ExecuteAsync("ROLLBACK");
        await old.ExecuteAsync("INSERT INTO t VALUES (41, 2)");
        var after = await SqlPartialIndexTests.Rows(session, "SELECT id, val FROM t WHERE id = 41");

        // Assert
        conflict.ShouldBeAssignableTo<DatabaseException>().Diagnostics.Single().Code.ShouldBe("CS04005");
        sought.ShouldBe(scanned);
        sought.ShouldHaveSingleItem()[1].ShouldBe(0);
        after.ShouldHaveSingleItem()[1].ShouldBe(2);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Key lookup: Should check a foreign key by one entry whatever the shape of the parent's key")]
    [InlineData("id INT NOT NULL, note TEXT, CONSTRAINT pk PRIMARY KEY (id)", "id", "a INT", "7", "8", "pk")]
    [InlineData("a INT, b INT, note TEXT, CONSTRAINT uq UNIQUE (a, b)", "a, b", "a INT, b INT", "7, 1", "1, 7", "uq")]
    [InlineData("a INT, b INT, note TEXT, CONSTRAINT uq UNIQUE (a, b)", "b, a", "b INT, a INT", "1, 7", "7, 1", "uq")]
    [InlineData("name TEXT COLLATE case_insensitive, note TEXT, CONSTRAINT uq UNIQUE (name)", "name", "name TEXT COLLATE case_insensitive", "'SEVEN'", "'seve'", "uq")]
    [InlineData("a DECIMAL(9, 2), b DOUBLE PRECISION, note TEXT, CONSTRAINT uq UNIQUE (b, a)", "a, b", "a DECIMAL(9, 2), b DOUBLE PRECISION", "7.0, 0.5", "7.0, 0.25", "uq")]
    public async Task ExecuteAsync_ReferencedKeyOfAnyShape_ShouldReadOneEntry(string parent, string referenced, string child, string present, string missing,
        string index)
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        string columns = string.Join(", ", child.Split(", ").Where(static column => char.IsLetter(column[0])).Select(static column => column.Split(' ')[0]));
        await session.ExecuteAsync($"CREATE TABLE parent ({parent})");
        await session.ExecuteAsync($"INSERT INTO parent ({referenced}, note) VALUES ({present.Replace("SEVEN", "Seven")}, 'read by nobody')");
        await session.ExecuteAsync($"CREATE TABLE child ({child}, CONSTRAINT fk FOREIGN KEY ({columns}) REFERENCES parent ({referenced}))");

        // Act
        int decoded = await CountDecodedAsync(() => session.ExecuteAsync($"INSERT INTO child VALUES ({present}), ({present})").AsTask());
        var metrics = session.LastStatementMetrics.ShouldNotBeNull();
        var failure = await Record.ExceptionAsync(() => session.ExecuteAsync($"INSERT INTO child VALUES ({missing})").AsTask());

        // Assert
        decoded.ShouldBe(0);
        metrics.AccessPath.ShouldBe($"constraint-seek:{index}");
        metrics.RecordsExamined.ShouldBe(2);
        metrics.ConstraintKeyComparisons.ShouldBe(0);
        failure.ShouldBeOfType<SqlConstraintViolationException>().Diagnostics.Single().Code.ShouldBe("CS03039");
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Key lookup: Should check a foreign key by the unique index beside another index of its column")]
    [InlineData("a_first", "id, note")]
    [InlineData("z_last", "id, note")]
    [InlineData("a_first", "id")]
    [InlineData("z_last", "id")]
    public async Task ExecuteAsync_AnotherIndexStartsWithTheKey_ShouldUseTheUniqueIndex(string name, string columns)
    {
        // Arrange: the other index has as many columns of the key, and its name comes before or after.
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE parent (id INT, note INT)");
        await session.ExecuteAsync($"CREATE INDEX {name} ON parent ({columns})");
        await session.ExecuteAsync("ALTER TABLE parent ADD CONSTRAINT keyed UNIQUE (id)");
        await session.ExecuteAsync("CREATE TABLE child (id INT REFERENCES parent(id))");
        await session.ExecuteAsync("INSERT INTO parent VALUES (1, 1), (2, 2)");

        // Act
        await session.ExecuteAsync("INSERT INTO child VALUES (1), (2)");

        // Assert
        session.LastStatementMetrics.ShouldNotBeNull().AccessPath.ShouldBe("constraint-seek:keyed");
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Key lookup: Should find the parent in a unique index of its own order and direction")]
    public async Task ExecuteAsync_DescendingUniqueIndex_ShouldFindTheParent()
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE parent (a INT, b TEXT)");
        await session.ExecuteAsync("CREATE UNIQUE INDEX uq ON parent (b DESC, a)");
        await session.ExecuteAsync("INSERT INTO parent VALUES (1, 'one'), (2, 'two'), (3, 'three')");
        await session.ExecuteAsync("CREATE TABLE child (a INT, b TEXT, FOREIGN KEY (a, b) REFERENCES parent(a, b))");

        // Act
        int decoded = await CountDecodedAsync(() => session.ExecuteAsync("INSERT INTO child VALUES (1, 'one'), (2, 'two'), (3, 'three')").AsTask());
        string? path = session.LastStatementMetrics.ShouldNotBeNull().AccessPath;
        var failure = await Record.ExceptionAsync(() => session.ExecuteAsync("INSERT INTO child VALUES (1, 'two')").AsTask());

        // Assert
        decoded.ShouldBe(0);
        path.ShouldBe("constraint-seek:uq");
        failure.ShouldBeOfType<SqlConstraintViolationException>().Diagnostics.Single().Code.ShouldBe("CS03039");
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Key lookup: Should read no column of the parent row and still tell a row that is gone")]
    [InlineData("INSERT INTO child VALUES (2, 7)")]
    [InlineData("INSERT INTO child SELECT 2, 7")]
    [InlineData("UPDATE child SET parent = 7")]
    [InlineData("INSERT INTO child VALUES (1, 7) ON CONFLICT (id) DO UPDATE SET parent = EXCLUDED.parent")]
    [InlineData("MERGE INTO child USING (SELECT 1 AS id) AS s ON child.id = s.id WHEN MATCHED THEN UPDATE SET parent = 7")]
    public async Task ExecuteAsync_ParentRowDamaged_ShouldReadItsStampsOnly(string sql)
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE parent (id INT PRIMARY KEY, note TEXT, extra INT)");
        await session.ExecuteAsync("CREATE TABLE child (id INT PRIMARY KEY, parent INT REFERENCES parent(id))");
        await session.ExecuteAsync("INSERT INTO parent VALUES (7, 'seven', 1), (8, 'eight', 1)");
        await session.ExecuteAsync("INSERT INTO child VALUES (1, 8)");
        var parent = database.Catalog.TryGetTable("dbo", "parent", out var table) ? table : throw new InvalidOperationException();
        var storage = database.DataStorage;
        (PageId PageId, int SlotIndex) location = default;
        byte[] record = [];
        using (var iterator = storage.GetUnitIterator(parent.ObjectId))
        {
            while (iterator.MoveNext())
            {
                var unit = iterator.Current;
                if (!Equals(SqlRowCodec.Decode(unit.Data.Span, parent, out _, out _, out _)[0], 7)) { continue; }
                location = (unit.PageId, unit.SlotIndex);
                record = unit.Data.ToArray();
            }
        }
        await using var transaction = await session.BeginTransactionAsync();

        // Act: the row's first column is no value any more, then its stamps hide it, then it is gone from beneath its entry.
        byte[] damaged = record.ToArray();
        damaged[SqlRowCodec.VersionPrefixSize] = 0xEE;
        Write(storage, bracket => storage.UpdateRow(bracket, location.PageId, location.SlotIndex, damaged));
        await session.ExecuteAsync("SAVEPOINT s");
        var checkedAlone = await session.ExecuteAsync(sql);
        await session.ExecuteAsync("ROLLBACK TO SAVEPOINT s");
        byte[] deleted = SqlRowCodec.WithDeleter(record, SqlRowCodec.ReadStamps(record).Writer);
        Write(storage, bracket => storage.UpdateRow(bracket, location.PageId, location.SlotIndex, deleted));
        var hidden = await Record.ExceptionAsync(() => session.ExecuteAsync(sql).AsTask());
        await session.ExecuteAsync("ROLLBACK TO SAVEPOINT s");
        Write(storage, bracket => storage.DeleteRow(bracket, location.PageId, location.SlotIndex));
        var gone = await Record.ExceptionAsync(() => session.ExecuteAsync(sql).AsTask());

        // Assert
        checkedAlone.AffectedCount.ShouldBe(1);
        hidden.ShouldBeOfType<SqlConstraintViolationException>().Diagnostics.Single().Code.ShouldBe("CS03039");
        gone.ShouldBeOfType<SqlConstraintViolationException>().Diagnostics.Single().Code.ShouldBe("CS03039");
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Key lookup: Should find the row behind an entry of the key that has no row")]
    public async Task ExecuteAsync_EntryWithoutRowBesideTheRow_ShouldFindTheRow()
    {
        // Arrange: a second entry of the key names a slot that never was. It has the larger reference, so it is found first.
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE parent (id INT, note TEXT, CONSTRAINT pk PRIMARY KEY (id))");
        await session.ExecuteAsync("CREATE TABLE child (id INT PRIMARY KEY, parent INT REFERENCES parent(id))");
        await session.ExecuteAsync("INSERT INTO parent VALUES (7, 'seven')");
        var parent = database.Catalog.TryGetTable("dbo", "parent", out var table) ? table : throw new InvalidOperationException();
        database.IndexManager.TryGetIndex(parent.ObjectId, "pk", out var tree).ShouldBeTrue();
        var storage = database.DataStorage;
        using (var iterator = storage.GetUnitIterator(parent.ObjectId))
        {
            iterator.MoveNext().ShouldBeTrue();
            var unit = iterator.Current;
            var key = new IndexKey(SqlIndexKeyEncoding.EncodeKey(new DatabaseKeyWriter(), parent, null, [0], [7], null, Collation.Binary));
            using var bracket = storage.BeginTransaction();
            await tree!.InsertVersionAsync(bracket, key, SqlRecordLocation.Pack(unit.PageId, unit.SlotIndex + 40),
                SqlRowCodec.ReadStamps(unit.Data.Span).Writer, TransactionSequence.None);
            bracket.Commit();
        }

        // Act
        var found = await SqlPartialIndexTests.Rows(session, "SELECT note FROM parent WHERE id = 7");
        int examined = (int)session.LastStatementMetrics.ShouldNotBeNull().RecordsExamined;
        var inserted = await session.ExecuteAsync("INSERT INTO child VALUES (1, 7)");

        // Assert: the entry without a row, then both entries through a cursor.
        found.ShouldHaveSingleItem()[0].ShouldBe("seven");
        examined.ShouldBe(3);
        inserted.AffectedCount.ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Key lookup: Should keep the parent row a statement found until its transaction ends")]
    [InlineData("INSERT INTO child VALUES (2, 7)")]
    [InlineData("UPDATE child SET parent = 7")]
    [InlineData("DELETE FROM child")]
    public async Task ExecuteAsync_ParentFoundByKey_ShouldLockIt(string sql)
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await using var other = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE parent (id INT PRIMARY KEY)");
        await session.ExecuteAsync("CREATE TABLE child (id INT PRIMARY KEY, parent INT REFERENCES parent(id))");
        await session.ExecuteAsync("INSERT INTO parent VALUES (7), (8), (9)");
        await session.ExecuteAsync("INSERT INTO child VALUES (1, 8)");
        int locked = sql.StartsWith("DELETE", StringComparison.Ordinal) ? 8 : 7;
        await session.ExecuteAsync("BEGIN");
        await session.ExecuteAsync(sql);

        // Act: the row no child names is free, and the one the statement found is not.
        await other.ExecuteAsync("DELETE FROM parent WHERE id = 9");
        var pending = other.ExecuteAsync($"DELETE FROM parent WHERE id = {locked}").AsTask();
        bool waited = !pending.IsCompleted;
        await session.ExecuteAsync("COMMIT");
        var failure = await Record.ExceptionAsync(() => pending);

        // Assert
        waited.ShouldBeTrue();
        if (locked == 8) { failure.ShouldBeNull(); }
        else { failure.ShouldBeOfType<SqlConstraintViolationException>().Diagnostics.Single().Code.ShouldBe("CS03039"); }
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Key lookup: Should refuse a foreign key whose equal keys are not equal values")]
    [InlineData("CREATE TABLE child (id INT, k mood REFERENCES parent(k))")]
    [InlineData("CREATE TABLE child (id INT, k mood_domain REFERENCES parent(k))")]
    [InlineData("CREATE TABLE child (id INT, k TEXT REFERENCES parent(k))")]
    [InlineData("CREATE TABLE child (id INT, k size REFERENCES words(k))")]
    [InlineData("ALTER TABLE free ADD CONSTRAINT fk FOREIGN KEY (k) REFERENCES parent(k)")]
    [InlineData("ALTER TABLE free ADD COLUMN other mood REFERENCES parent(k)")]
    public async Task ExecuteAsync_ReferenceToAnotherEnumType_ShouldBeRefused(string sql)
    {
        // Arrange: the first labels of both types have the same position, which is what a key holds.
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TYPE size AS ENUM ('small', 'large')");
        await session.ExecuteAsync("CREATE TYPE mood AS ENUM ('sad', 'happy')");
        await session.ExecuteAsync("CREATE DOMAIN mood_domain AS mood");
        await session.ExecuteAsync("CREATE TABLE parent (k size PRIMARY KEY)");
        await session.ExecuteAsync("CREATE TABLE words (k TEXT PRIMARY KEY)");
        await session.ExecuteAsync("CREATE TABLE free (id INT, k mood)");
        await session.ExecuteAsync("INSERT INTO parent VALUES ('small')");

        // Act
        var failure = await Record.ExceptionAsync(() => session.ExecuteAsync(sql).AsTask());

        // Assert
        failure.ShouldBeOfType<SqlExecutionException>().Diagnostics.Single().Code.ShouldBe("CS02055");
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Key lookup: Should check a foreign key between columns of one enum type")]
    [InlineData("size")]
    [InlineData("size_domain")]
    public async Task ExecuteAsync_ReferenceToTheSameEnumType_ShouldFindTheLabel(string type)
    {
        // Arrange: the labels added later take places before and between the first ones.
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TYPE size AS ENUM ('small', 'large')");
        await session.ExecuteAsync("CREATE DOMAIN size_domain AS size");
        await session.ExecuteAsync("CREATE TABLE parent (k size PRIMARY KEY)");
        await session.ExecuteAsync("INSERT INTO parent VALUES ('small'), ('large')");
        await session.ExecuteAsync($"CREATE TABLE child (k {type} REFERENCES parent(k))");
        await session.ExecuteAsync("ALTER TYPE size ADD VALUE 'medium' BEFORE 'large'");
        await session.ExecuteAsync("ALTER TYPE size ADD VALUE 'tiny' BEFORE 'small'");
        await session.ExecuteAsync("INSERT INTO parent VALUES ('tiny')");

        // Act
        var found = await session.ExecuteAsync("INSERT INTO child VALUES ('tiny'), ('small'), ('large')");
        var path = session.LastStatementMetrics.ShouldNotBeNull().AccessPath;
        var failure = await Record.ExceptionAsync(() => session.ExecuteAsync("INSERT INTO child VALUES ('medium')").AsTask());

        // Assert
        found.AffectedCount.ShouldBe(3);
        path.ShouldNotBeNull().ShouldStartWith("constraint-seek:");
        failure.ShouldBeOfType<SqlConstraintViolationException>().Diagnostics.Single().Code.ShouldBe("CS03039");
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Key lookup: Should refuse a parent that changed after the snapshot of the child's writer")]
    [InlineData("DELETE FROM parent WHERE id = 7", 7, "CS04005")]
    [InlineData("DELETE FROM parent WHERE id = 7; INSERT INTO parent VALUES (7, 1)", 7, "CS04005")]
    [InlineData("UPDATE parent SET note = 1 WHERE id = 7", 7, "CS04005")]
    [InlineData("UPDATE parent SET id = 9 WHERE id = 7", 7, "CS04005")]
    [InlineData("UPDATE parent SET id = 9 WHERE id = 7", 9, "CS03039")]
    [InlineData("INSERT INTO parent VALUES (9, 1)", 9, "CS03039")]
    public async Task ExecuteAsync_ParentChangedAfterSnapshot_ShouldFail(string change, int key, string code)
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await using var other = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE parent (id INT PRIMARY KEY, note INT)");
        await session.ExecuteAsync("CREATE TABLE child (id INT PRIMARY KEY, parent INT REFERENCES parent(id))");
        await session.ExecuteAsync("INSERT INTO parent VALUES (7, 0), (8, 0)");
        await session.ExecuteAsync("BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ");
        await session.ExecuteAsync("INSERT INTO child VALUES (1, 8)");
        foreach (string statement in change.Split("; ")) { await other.ExecuteAsync(statement); }

        // Act
        var failure = await Record.ExceptionAsync(() => session.ExecuteAsync($"INSERT INTO child VALUES (2, {key})").AsTask());

        // Assert
        failure.ShouldBeAssignableTo<DatabaseException>().Diagnostics.Single().Code.ShouldBe(code);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Key lookup: Should refuse a parent key when a snapshot sees it twice and one of its rows is gone")]
    [InlineData("(1, 'a'), (1, 'b')", "a", "CS04005")]
    [InlineData("(1, 'a'), (1, 'b')", "b", "CS04005")]
    [InlineData("(1, 'a'), (2, 'b')", "b", null)]
    public async Task ExecuteAsync_SnapshotSeesTheParentKeyTwice_ShouldCheckBothRows(string rows, string deleted, string? code)
    {
        // Arrange: the unique index comes after the snapshot, when one row of key 1 is left.
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await using var old = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE parent (id INT NOT NULL, note TEXT)");
        await session.ExecuteAsync($"INSERT INTO parent VALUES {rows}");
        await old.ExecuteAsync("BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ");
        await old.ExecuteAsync("SELECT * FROM parent");
        await session.ExecuteAsync($"DELETE FROM parent WHERE note = '{deleted}'");
        await session.ExecuteAsync("ALTER TABLE parent ADD CONSTRAINT uq UNIQUE (id)");
        await session.ExecuteAsync("CREATE TABLE child (id INT, parent INT REFERENCES parent (id))");

        // Act
        var failure = await Record.ExceptionAsync(() => old.ExecuteAsync("INSERT INTO child VALUES (1, 1)").AsTask());

        // Assert
        (failure as DatabaseException)?.Diagnostics.Single().Code.ShouldBe(code);
        (failure is null).ShouldBe(code is null);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Key lookup: Should not find a parent that the same statement deletes")]
    [InlineData("DELETE FROM parent WHERE id IN (1, 2)", false)]
    [InlineData("DELETE FROM parent WHERE id IN (1, 3)", true)]
    [InlineData("DELETE FROM parent USING names WHERE parent.id = names.id AND names.id <= 2", false)]
    [InlineData("DELETE FROM parent USING names WHERE parent.id = names.id AND names.id <> 2", true)]
    public async Task ExecuteAsync_DefaultParentDeletedToo_ShouldBeRefused(string sql, bool kept)
    {
        // Arrange: the child of parent 1 moves to its default, parent 2, which can be among the deleted rows.
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE names (id INT)");
        await session.ExecuteAsync("INSERT INTO names VALUES (1), (2), (3)");
        await session.ExecuteAsync("CREATE TABLE parent (id INT PRIMARY KEY)");
        await session.ExecuteAsync("INSERT INTO parent VALUES (1), (2), (3)");
        await session.ExecuteAsync("CREATE TABLE child (id INT, parent INT DEFAULT 2 REFERENCES parent(id) ON DELETE SET DEFAULT)");
        await session.ExecuteAsync("INSERT INTO child VALUES (1, 1)");

        // Act
        var failure = await Record.ExceptionAsync(() => session.ExecuteAsync(sql).AsTask());

        // Assert
        if (kept) { failure.ShouldBeNull(); }
        else { failure.ShouldBeOfType<SqlConstraintViolationException>().Diagnostics.Single().Code.ShouldBe("CS03039"); }
        (await SqlPartialIndexTests.Rows(session, "SELECT parent FROM child"))[0][0].ShouldBe(kept ? 2 : 1);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Key lookup: Should count the parent rows a joined UPDATE reads")]
    public async Task ExecuteAsync_JoinedUpdateOfAReference_ShouldCountTheParentReads()
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE parent (id INT PRIMARY KEY)");
        await session.ExecuteAsync("INSERT INTO parent VALUES (1), (2), (3)");
        await session.ExecuteAsync("CREATE TABLE free (id INT PRIMARY KEY, parent INT)");
        await session.ExecuteAsync("CREATE TABLE child (id INT PRIMARY KEY, parent INT REFERENCES parent(id))");

        // Act
        long free = await CountReadsAsync("free");
        long child = await CountReadsAsync("child");

        // Assert: the check of each row reads its parent, and so does the check of the parent under its lock.
        (child - free).ShouldBe(2 * 3);

        async Task<long> CountReadsAsync(string table)
        {
            await session.ExecuteAsync($"INSERT INTO {table} VALUES (1, NULL), (2, NULL), (3, NULL)");
            await session.ExecuteAsync($"UPDATE {table} SET parent = parent.id FROM parent WHERE {table}.id = parent.id");
            return session.LastStatementMetrics.ShouldNotBeNull().RowReads;
        }
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Key lookup: Should cost the same for a foreign key to a narrow and to a wide table")]
    public async Task ExecuteAsync_ReferencedRowsOfAnyWidth_ShouldNotPayForTheirColumns()
    {
        // Arrange
        const int rows = 500;
        string text = new('x', 400);
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE narrow (id INT PRIMARY KEY)");
        await session.ExecuteAsync("CREATE TABLE wide (id INT PRIMARY KEY, a VARCHAR(400), b VARCHAR(400), c VARCHAR(400))");
        await session.ExecuteAsync($"INSERT INTO narrow SELECT g FROM generate_series(1, {rows}) AS g");
        await session.ExecuteAsync($"INSERT INTO wide SELECT g, '{text}', '{text}', '{text}' FROM generate_series(1, {rows}) AS g");
        await session.ExecuteAsync("CREATE TABLE free (id INT PRIMARY KEY, parent INT)");
        await session.ExecuteAsync("CREATE TABLE of_narrow (id INT PRIMARY KEY, parent INT REFERENCES narrow(id))");
        await session.ExecuteAsync("CREATE TABLE of_wide (id INT PRIMARY KEY, parent INT REFERENCES wide(id))");

        // Act
        long free = Measure("free");
        long narrow = Measure("of_narrow");
        long wide = Measure("of_wide");

        // Assert: reading the wide row would add more than 2,400 bytes.
        _output.WriteLine($"bytes for each row: {free:N0} without a foreign key, {narrow:N0} to a narrow and {wide:N0} to a wide table");
        (narrow - free).ShouldBeInRange(1, 1_400);
        (wide - narrow).ShouldBeInRange(-200, 200);

        long Measure(string table)
        {
            long minimum = long.MaxValue;
            for (int round = 0; round < 4; round++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                var pending = session.ExecuteAsync($"INSERT INTO {table} SELECT {rows * round} + id, id FROM narrow");
                pending.IsCompleted.ShouldBeTrue();
                pending.GetAwaiter().GetResult().AffectedCount.ShouldBe(rows);
                minimum = Math.Min(minimum, (GC.GetAllocatedBytesForCurrentThread() - before) / rows);
            }

            return minimum;
        }
    }

    private static SqlDatabaseEngine CreateEngine()
        => SqlDatabaseEngine.Create("keys", new SqlDatabaseEngineOptions
        {
            CheckpointInterval = TimeSpan.FromHours(1),
            MaintenanceInterval = TimeSpan.FromHours(1),
        });

    private static void Write(SqlStorage storage, Action<StorageTransaction> change)
    {
        using var bracket = storage.BeginTransaction();
        change(bracket);
        bracket.Commit();
    }

    private static async Task<int> CountDecodedAsync(Func<Task> action)
    {
        int decoded = 0;
        SqlPlanExecutor.RowDecoded = _ => Interlocked.Increment(ref decoded);
        try { await action(); }
        finally { SqlPlanExecutor.RowDecoded = null; }

        return decoded;
    }
}
