using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

/// <summary>
/// Row records that pass their page's checksum and owner check and still do not decode (#1362).
/// Every read of a row (the index seek through <c>Storage.TryReadRecord</c> with the table's object
/// id, the scan through the table's owner-scoped iterator) finds the record in a live slot of the
/// table's own page chain, so a record that does not decode is damaged. Before the fix a record too
/// short for its stamps or whose object-id prefix named another object read as "not this table's"
/// and the row vanished from the result, a malformed component failed with a type error that named
/// no page, and a component of another type decoded as a value of that type. Each damage here is
/// written through the storage API in its own committed bracket, and the page is then evicted, so
/// the statement reads it back from the data file and its checksum verifies.
/// </summary>
[Collection(SqlRecordDecodeRaceCollection.Name)]
public sealed class SqlRecordDecodeIntegrityTests
{
    private const string seek = "SELECT id FROM t WHERE val = 20";

    /// <summary>The shortest time the scan race runs.</summary>
    private static readonly TimeSpan _raceMinimum = TimeSpan.FromSeconds(2);

    /// <summary>The longest the scan race waits past its minimum for the work it needs.</summary>
    private static readonly TimeSpan _raceCeiling = TimeSpan.FromSeconds(60);

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Upsert: damage behind a live unique entry is corruption rather than a conflict")]
    [InlineData(RecordDamage.InvalidTag)]
    [InlineData(RecordDamage.OtherType)]
    [InlineData(RecordDamage.OtherObject)]
    [InlineData(RecordDamage.Truncated)]
    [InlineData(RecordDamage.ShorterThanStamps)]
    public async Task ExecuteAsync_DamagedLiveUniqueRow_ShouldThrowCorruption(RecordDamage damage)
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("upsert-damage");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t (id INT PRIMARY KEY, val INT NOT NULL)");
        await session.ExecuteAsync("INSERT INTO t VALUES (1,10)");
        var damaged = RowLocation(database, id: 1);
        Damage(database, damaged, damage);

        // Act / Assert
        var failure = await Should.ThrowAsync<DatabaseCorruptionException>(async () => await session.ExecuteAsync(
            "INSERT INTO t VALUES (1,20) ON CONFLICT(id) DO UPDATE SET val = EXCLUDED.val"));
        failure.PageId.ShouldBe(damaged.Unpack().PageId);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Record decode: ON CONFLICT reports a damaged row that a newer transaction wrote as damage, not as a conflict to retry (#1524)")]
    [InlineData(RecordDamage.InvalidTag, "DO UPDATE SET val = EXCLUDED.val", true)]
    [InlineData(RecordDamage.OtherObject, "DO UPDATE SET val = EXCLUDED.val", true)]
    [InlineData(RecordDamage.OtherObject, "DO NOTHING", true)]
    [InlineData(RecordDamage.ShorterThanStamps, "DO NOTHING", true)]
    [InlineData(RecordDamage.InvalidTag, "DO NOTHING", false)]
    public async Task ExecuteAsync_DamagedNewerUniqueRow_ShouldThrowWhatTheActionReads(RecordDamage damage, string action, bool corrupt)
    {
        // Arrange: the row was committed after the snapshot, which makes an intact one a conflict.
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("upsert-damage");
        await using var session = await database.CreateSessionAsync();
        await using var old = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t (id INT PRIMARY KEY, val INT NOT NULL)");
        await using var transaction = await old.BeginTransactionAsync(IsolationLevel.Snapshot);
        await SqlPartialIndexTests.Rows(old, "SELECT * FROM t");
        await session.ExecuteAsync("INSERT INTO t VALUES (1,10)");
        Damage(database, RowLocation(database, id: 1), damage);

        // Act
        var failure = await Record.ExceptionAsync(() => old.ExecuteAsync($"INSERT INTO t VALUES (1,20) ON CONFLICT(id) {action}").AsTask());

        // Assert: DO NOTHING does not read the values.
        failure.ShouldBeOfType(corrupt ? typeof(DatabaseCorruptionException) : typeof(DatabaseTransactionAbortedException));
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Record decode: ON CONFLICT DO NOTHING fails on a row its first bytes do not name and reads no value of it (#1524)")]
    [InlineData(RecordDamage.InvalidTag, false)]
    [InlineData(RecordDamage.Truncated, false)]
    [InlineData(RecordDamage.OtherObject, true)]
    [InlineData(RecordDamage.ShorterThanStamps, true)]
    public async Task ExecuteAsync_DamagedLiveUniqueRowDoNothing_ShouldReadItsStampsAlone(RecordDamage damage, bool corrupt)
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("upsert-damage");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t (id INT PRIMARY KEY, val INT NOT NULL)");
        await session.ExecuteAsync("INSERT INTO t VALUES (1,10)");
        Damage(database, RowLocation(database, id: 1), damage);

        // Act
        DatabaseResult? result = null;
        var failure = await Record.ExceptionAsync(async () => result = await session.ExecuteAsync("INSERT INTO t VALUES (1,20) ON CONFLICT(id) DO NOTHING"));

        // Assert
        if (corrupt)
        {
            failure.ShouldBeOfType<DatabaseCorruptionException>();
            return;
        }

        failure.ShouldBeNull();
        result.ShouldNotBeNull().AffectedCount.ShouldBe(0);
    }

    /// <summary>How a test damages a row record.</summary>
    public enum RecordDamage
    {
        /// <summary>The first column's type tag is no type at all.</summary>
        InvalidTag,

        /// <summary>The first column's INT tag names a REAL, which has the same width.</summary>
        OtherType,

        /// <summary>The object-id prefix names another object.</summary>
        OtherObject,

        /// <summary>The record ends inside the first column's component.</summary>
        Truncated,

        /// <summary>The record is shorter than its version stamps.</summary>
        ShorterThanStamps,
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Record decode: an index seek over a row that does not decode fails with StorageCorruptionException (#1362)")]
    [InlineData(RecordDamage.InvalidTag)]
    [InlineData(RecordDamage.OtherType)]
    [InlineData(RecordDamage.OtherObject)]
    [InlineData(RecordDamage.Truncated)]
    [InlineData(RecordDamage.ShorterThanStamps)]
    public async Task Select_IndexSeekOverRowThatDoesNotDecode_ShouldFailWithStorageCorruption(RecordDamage damage)
    {
        // Arrange: three rows on one page behind an index; the middle one damaged.
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("seek-db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t (id INT NOT NULL, val INT NOT NULL)");
        await session.ExecuteAsync("CREATE INDEX ix_val ON t (val)");
        await session.ExecuteAsync("INSERT INTO t (id, val) VALUES (1, 10), (2, 20), (3, 30)");
        var damaged = RowLocation(database, id: 2);
        Damage(database, damaged, damage);

        // Act
        var failure = await Should.ThrowAsync<DatabaseCorruptionException>(() => Ids(session, seek));
        var neighbour = await Ids(session, "SELECT id FROM t WHERE val = 10");

        // Assert: the failure names the record; the page itself reads, so the row beside it does.
        var (page, slot) = damaged.Unpack();
        failure.PageId.ShouldBe(page);
        var corruption = failure.InnerException.ShouldBeOfType<StorageCorruptionException>();
        corruption.SlotIndex.ShouldBe(slot);
        corruption.InnerException.ShouldBeOfType<DatabaseTypeException>();
        corruption.Message.ShouldStartWith(
            $"Corrupt record at page {(long)page}, slot {slot}: Row of table 'dbo.t' (object {Table(database).ObjectId}) does not decode: ", Case.Sensitive);
        neighbour.ShouldBe([1]);
        session.LastStatementMetrics.ShouldNotBeNull().AccessPath.ShouldBe("seek:ix_val");
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Record decode: a scan over a row that does not decode fails with StorageCorruptionException (#1362)")]
    [InlineData(RecordDamage.InvalidTag)]
    [InlineData(RecordDamage.OtherType)]
    [InlineData(RecordDamage.OtherObject)]
    [InlineData(RecordDamage.Truncated)]
    [InlineData(RecordDamage.ShorterThanStamps)]
    public async Task Select_ScanOverRowThatDoesNotDecode_ShouldFailWithStorageCorruption(RecordDamage damage)
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("scan-db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t (id INT NOT NULL, val INT NOT NULL)");
        await session.ExecuteAsync("INSERT INTO t (id, val) VALUES (1, 10), (2, 20), (3, 30)");
        (await Ids(session, "SELECT id FROM t")).Order().ShouldBe([1, 2, 3]);
        session.LastStatementMetrics.ShouldNotBeNull().AccessPath.ShouldBe("scan");
        var damaged = RowLocation(database, id: 2);
        Damage(database, damaged, damage);

        // Act
        var failure = await Should.ThrowAsync<DatabaseCorruptionException>(() => Ids(session, "SELECT id FROM t"));

        // Assert
        var (page, slot) = damaged.Unpack();
        failure.PageId.ShouldBe(page);
        var corruption = failure.InnerException.ShouldBeOfType<StorageCorruptionException>();
        corruption.SlotIndex.ShouldBe(slot);
        corruption.InnerException.ShouldBeOfType<DatabaseTypeException>();
        corruption.Message.ShouldStartWith(
            $"Corrupt record at page {(long)page}, slot {slot}: Row of table 'dbo.t' (object {Table(database).ObjectId}) does not decode: ", Case.Sensitive);
        failure.Message.ShouldContain("does not decode", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Record decode: COUNT(*) reads the stamps of a row alone and fails where they name no row of the table")]
    [InlineData(RecordDamage.InvalidTag, false)]
    [InlineData(RecordDamage.OtherObject, true)]
    [InlineData(RecordDamage.ShorterThanStamps, true)]
    public async Task Select_CountOverDamagedRow_ShouldReadItsStampsAlone(RecordDamage damage, bool corrupt)
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("count-db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t (id INT NOT NULL, val INT NOT NULL)");
        await session.ExecuteAsync("INSERT INTO t (id, val) VALUES (1, 10), (2, 20), (3, 30)");
        var damaged = RowLocation(database, id: 2);
        Damage(database, damaged, damage);
        object?[][] rows = [];

        // Act
        var failure = await Record.ExceptionAsync(async () => rows = await SqlPartialIndexTests.Rows(session, "SELECT COUNT(*) FROM t"));

        // Assert
        if (corrupt) { failure.ShouldBeOfType<DatabaseCorruptionException>().PageId.ShouldBe(damaged.Unpack().PageId); }
        else
        {
            failure.ShouldBeNull();
            rows.Single()[0].ShouldBe(3L);
        }
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Record decode: eviction waits for a recorded pin release and restores the pool (#1789)")]
    public async Task Evict_OverlappingPin_ShouldWaitForReleaseAndRestoreCapacity()
    {
        // Arrange: force the same transient all-pinned condition as a background reader.
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("evict-db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t (id INT NOT NULL, val INT NOT NULL)");
        await session.ExecuteAsync("INSERT INTO t VALUES (1,10)");
        var location = RowLocation(database, 1);
        int capacity = database.DataStorage.BufferPoolCapacity, refusals = 0;
        using var pinned = database.DataStorage.PageManager.GetPage(location.Unpack().PageId);

        // Act: the observed refusal releases the competing lease, without a timing window.
        Evict(database, location.Unpack().PageId, () => { if (refusals++ == 0) { pinned.Dispose(); } });

        // Assert
        refusals.ShouldBeGreaterThan(0);
        database.DataStorage.BufferPoolCapacity.ShouldBe(capacity);
        (await Ids(session, "SELECT id FROM t")).ShouldBe([1]);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Record decode: a write's target scan and an index build over a row that does not decode fail without changing the table (#1362)")]
    public async Task UpdateAndCreateIndex_OverRowThatDoesNotDecode_ShouldFailWithStorageCorruption()
    {
        // Arrange: the damage that used to vanish from every read, a prefix naming another object.
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("write-db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t (id INT NOT NULL, val INT NOT NULL, label TEXT)");
        await session.ExecuteAsync("INSERT INTO t VALUES (1, 10, 'a'), (2, 20, 'café'), (3, 30, 'c')");
        var damaged = RowLocation(database, id: 2);
        byte[] original = Damage(database, damaged, RecordDamage.OtherObject);

        // Act
        var update = await Should.ThrowAsync<DatabaseCorruptionException>(
            () => session.ExecuteAsync("UPDATE t SET val = val + 1").AsTask());
        var build = await Should.ThrowAsync<DatabaseCorruptionException>(
            () => session.ExecuteAsync("CREATE INDEX ix_val ON t (val)").AsTask());
        Rewrite(database, damaged, original);
        var values = await Ids(session, "SELECT val FROM t");

        // Assert: with the record repaired, the table reads as it did; neither statement left an
        // effect behind.
        update.PageId.ShouldBe(damaged.Unpack().PageId);
        build.PageId.ShouldBe(damaged.Unpack().PageId);
        values.Order().ShouldBe([10, 20, 30]);
        session.LastStatementMetrics.ShouldNotBeNull().AccessPath.ShouldBe("scan");
        database.Catalog.TryGetIndex(Table(database).ObjectId, "ix_val", out _).ShouldBeFalse();

        // Keep the type tag, collation and terminator intact in a committed row.
        int offset = original.AsSpan().IndexOf("café"u8);
        offset.ShouldBeGreaterThanOrEqualTo(0);
        Rewrite(database, damaged, Patched(original, offset, 0x80));
        var failure = await Should.ThrowAsync<DatabaseCorruptionException>(
            () => SqlPartialIndexTests.Rows(session, "SELECT label FROM t"));
        failure.Code.ShouldBe("CK06003");
        var (page, slot) = damaged.Unpack();
        failure.PageId.ShouldBe(page);
        var corruption = failure.InnerException.ShouldBeOfType<StorageCorruptionException>();
        corruption.SlotIndex.ShouldBe(slot);
        corruption.InnerException.ShouldBeOfType<DatabaseTypeException>().Message.ShouldStartWith("CK02016:", Case.Sensitive);
    }

    /// <summary>
    /// A stale index entry can name a slot whose page was freed and handed to another table: the
    /// slot holds that table's record, whose object-id prefix is not this table's. That record is
    /// not this table's to decode, so the owner check of the read skips it before any decode runs.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Record decode: an entry whose row page now belongs to another table is skipped, not reported as corruption (#1362)")]
    public async Task Select_IndexEntryOverPageReallocatedToAnotherTable_ShouldSkipTheEntry()
    {
        // Arrange: t's only row is deleted beneath its entry, which frees its page; u's first row
        // takes the page, in the slot t's entry names.
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("foreign-db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t (id INT NOT NULL, val INT NOT NULL)");
        await session.ExecuteAsync("CREATE INDEX ix_val ON t (val)");
        await session.ExecuteAsync("INSERT INTO t (id, val) VALUES (2, 20)");
        await session.ExecuteAsync("CREATE TABLE u (id INT NOT NULL, val INT NOT NULL)");
        var (page, slot) = RowLocation(database, id: 2).Unpack();
        using (var bracket = database.DataStorage.BeginTransaction())
        {
            database.DataStorage.DeleteRow(bracket, page, slot);
            bracket.Commit();
        }

        await session.ExecuteAsync("INSERT INTO u (id, val) VALUES (7, 20)");
        database.DataStorage.GetOwnerPages(Table(database, "u").ObjectId).ShouldBe([page]);
        database.DataStorage.TryReadRecord(page, slot, out _).ShouldBeTrue("u's row sits in the slot t's entry names");

        // Act
        var ids = await Ids(session, seek);

        // Assert
        ids.ShouldBeEmpty();
        session.LastStatementMetrics.ShouldNotBeNull().AccessPath.ShouldBe("seek:ix_val");
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Record decode: a scan skips a row whose slot was reclaimed, not reported as corruption (#1362)")]
    public async Task Select_ScanOverReclaimedSlot_ShouldSkipTheRow()
    {
        // Arrange: the middle row's slot deleted beneath the table, as the purge deletes it.
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("reclaimed-db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t (id INT NOT NULL, val INT NOT NULL)");
        await session.ExecuteAsync("INSERT INTO t (id, val) VALUES (1, 10), (2, 20), (3, 30)");
        var (page, slot) = RowLocation(database, id: 2).Unpack();
        using (var bracket = database.DataStorage.BeginTransaction())
        {
            database.DataStorage.DeleteRow(bracket, page, slot);
            bracket.Commit();
        }

        // Act
        var ids = await Ids(session, "SELECT id FROM t");

        // Assert
        ids.Order().ShouldBe([1, 3]);
        session.LastStatementMetrics.ShouldNotBeNull().AccessPath.ShouldBe("scan");
    }

    /// <summary>
    /// A write statement scans its targets before it locks them, and the latest-version check under
    /// the row lock reads the target's stamps again. A target damaged in between, so that its live
    /// slot holds a record too short for its stamps, fails the statement as corruption; before #1362
    /// the check reported it as a retryable write-write conflict that no retry could clear.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Record decode: a target damaged while its writer waits for the row lock fails with StorageCorruptionException, not a retryable conflict (#1362)")]
    public async Task Update_TargetDamagedWhileWaitingForItsRowLock_ShouldFailWithStorageCorruption()
    {
        // Arrange: the holder tombstones row 2 and keeps its lock; the waiter's UPDATE scans rows 1
        // and 2, takes row 1's lock and waits for row 2's.
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("latest-db");
        await using var holder = await database.CreateSessionAsync();
        await using var waiter = await database.CreateSessionAsync();
        await holder.ExecuteAsync("CREATE TABLE t (id INT NOT NULL, val INT NOT NULL)");
        await holder.ExecuteAsync("INSERT INTO t (id, val) VALUES (1, 10), (2, 20)");
        var first = RowLocation(database, id: 1);
        var target = RowLocation(database, id: 2);
        var transaction = await holder.BeginTransactionAsync();
        await holder.ExecuteAsync("UPDATE t SET val = 21 WHERE id = 2");
        var waiting = waiter.ExecuteAsync("UPDATE t SET val = val + 100", cancellationToken: TestTimeout.Token()).AsTask();
        await WaitUntilRowLockIsHeld(database, first);

        // Act: the version the waiter decoded is cut short beneath it, then the holder commits and
        // the waiter takes the lock.
        byte[] original = Damage(database, target, RecordDamage.ShorterThanStamps);
        await transaction.CommitAsync();
        var failure = await Should.ThrowAsync<DatabaseCorruptionException>(() => waiting);
        Rewrite(database, target, original);
        var values = await Ids(holder, "SELECT val FROM t");

        // Assert: the latest-version check reported it, not the decode; the waiter's statement
        // rolled back its change to row 1.
        var (page, slot) = target.Unpack();
        failure.PageId.ShouldBe(page);
        failure.InnerException.ShouldBeOfType<StorageCorruptionException>().Message.ShouldBe(
            $"The row record in slot {slot} of page {(long)page} of table 'dbo.t' holds 8 bytes, " +
            $"fewer than its {SqlRowCodec.StampHeaderSize}-byte version-stamp header.");
        values.Order().ShouldBe([10, 21]);
    }

    /// <summary>
    /// A scan pins its page but takes no latch, so it can copy a slot while a writer reclaims it:
    /// a bracket rollback restores the page without the slot, or the last delete frees the page and
    /// clears it. The copy does not decode, but the slot was reclaimed, not damaged. The decode is
    /// confirmed by reading the slot again before it is reported, and the re-read finds the slot
    /// gone. The writer here inserts well-formed rows, reverts an insert and deletes every row,
    /// freeing the pages, as statements, failed statements and the version purge do. The test also
    /// covers the slot directory below the decode: on ARM64 a scan beside the inserts used to see a
    /// new slot count ahead of its entry and report the page as malformed, until the slotted page
    /// published both in order (Storage DESIGN, "The slot directory is published in order").
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Record decode: a scan racing rollbacks and page frees never reports a reclaimed row as corrupt (#1362)")]
    public async Task Select_ScanRacingReclamation_ShouldNeverReportCorruption()
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("race-db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t (id INT NOT NULL, label TEXT)");
        var table = Table(database);
        var storage = database.DataStorage;
        string label = new('x', 900);
        using var stop = new CancellationTokenSource();
        long cycles = 0;
        var writer = DedicatedTestTask.Run(() =>
        {
            var live = new List<SqlRowId>();
            int id = 0;
            while (!stop.IsCancellationRequested)
            {
                using (var bracket = storage.BeginTransaction())
                {
                    for (int index = 0; index < 16; index++)
                    {
                        var (page, slot) = storage.InsertRow(bracket, table.ObjectId, Row(table, id++, label));
                        live.Add(SqlRowId.Stored(page, slot));
                    }

                    bracket.Commit();
                }

                using (var bracket = storage.BeginTransaction())
                {
                    storage.InsertRow(bracket, table.ObjectId, Row(table, id++, label));
                    bracket.Rollback();
                }

                foreach (var location in live)
                {
                    using var bracket = storage.BeginTransaction();
                    var (page, slot) = location.Unpack();
                    storage.DeleteRow(bracket, page, slot);
                    bracket.Commit();
                }

                live.Clear();
                Interlocked.Increment(ref cycles);
            }
        });

        // Act: at least RaceMinimum, then until the writer has reclaimed under the scans several
        // times. A fixed window let a starved writer finish no cycle, so the race never happened.
        long scans = 0;
        Exception? failure = null;
        var elapsed = Stopwatch.StartNew();
        while (failure is null
            && !writer.IsCompleted
            && (elapsed.Elapsed < _raceMinimum
                || ((Interlocked.Read(ref cycles) < 20 || scans < 20) && elapsed.Elapsed < _raceMinimum + _raceCeiling)))
        {
            try
            {
                await Ids(session, "SELECT id FROM t");
                scans++;
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        }

        stop.Cancel();
        await writer;

        // Assert
        failure.ShouldBeNull();
        Interlocked.Read(ref cycles).ShouldBeGreaterThanOrEqualTo(20);
        scans.ShouldBeGreaterThanOrEqualTo(20);
    }

    private static SqlDatabaseEngine CreateEngine()
        => SqlDatabaseEngine.Create("sql-engine", new SqlDatabaseEngineOptions
        {
            CheckpointInterval = TimeSpan.FromHours(1),
            PageWriteBackInterval = TimeSpan.FromHours(1),
            MaintenanceInterval = TimeSpan.FromHours(1),
        });

    private static byte[] Row(SqlCatalogTable table, int id, string label)
        => SqlRowCodec.Encode(table, [id, label], new TransactionSequence(1));

    private static async Task<int[]> Ids(SqlDatabaseSession session, string sql)
    {
        var result = await session.ExecuteAsync(sql, cancellationToken: TestTimeout.Token());
        var resultSet = result.ShouldBeAssignableTo<DatabaseResultSet>();
        var ids = new List<int>();
        await foreach (var row in resultSet!.GetRowsAsync())
        {
            ids.Add(Convert.ToInt32(row.GetValue(0)));
        }

        return ids.ToArray();
    }

    private static SqlCatalogTable Table(SqlDatabase database, string name = "t")
    {
        database.Catalog.TryGetTable("dbo", name, out var table).ShouldBeTrue();
        return table;
    }

    private static SqlRowId RowLocation(SqlDatabase database, int id)
    {
        var table = Table(database);
        using var iterator = database.DataStorage.GetUnitIterator(table.ObjectId);
        while (iterator.MoveNext())
        {
            var unit = iterator.Current;
            if (Convert.ToInt32(SqlRowCodec.Decode(unit.Data.Span, table, out _, out _, out _)[0]) == id)
            {
                return SqlRowId.Stored(unit.PageId, unit.SlotIndex);
            }
        }

        throw new InvalidOperationException($"Row {id} was not found.");
    }

    /// <summary>
    /// Rewrites a row record damaged (<see cref="Rewrite"/>).
    /// </summary>
    /// <returns>The record as it was.</returns>
    private static byte[] Damage(SqlDatabase database, SqlRowId location, RecordDamage damage)
    {
        var (page, slot) = location.Unpack();
        byte[] record = database.DataStorage.ReadRow(page, slot).ToArray();
        const int idTag = SqlRowCodec.StampHeaderSize + 9;
        record[idTag].ShouldBe((byte)DatabaseType.Int32);

        byte[] damaged = damage switch
        {
            RecordDamage.InvalidTag => Patched(record, idTag, 0xEE),
            RecordDamage.OtherType => Patched(record, idTag, (byte)DatabaseType.Float32),
            RecordDamage.OtherObject => Patched(record, idTag - 1, (byte)(record[idTag - 1] ^ 0x01)),
            RecordDamage.Truncated => record[..(idTag + 3)],
            RecordDamage.ShorterThanStamps => record[..8],
            _ => throw new ArgumentOutOfRangeException(nameof(damage)),
        };

        Rewrite(database, location, damaged);
        return record;
    }

    /// <summary>
    /// Rewrites a row record through the storage API in a committed bracket, then evicts its page,
    /// which writes it back with its checksum recomputed: the next read verifies the page and finds
    /// the record in a live slot.
    /// </summary>
    private static void Rewrite(SqlDatabase database, SqlRowId location, byte[] record)
    {
        var (page, slot) = location.Unpack();
        var storage = database.DataStorage;
        using (var bracket = storage.BeginTransaction())
        {
            storage.UpdateRow(bracket, page, slot, record);
            bracket.Commit();
        }

        Evict(database, page);
    }

    /// <summary>
    /// Waits until another transaction holds a row's exclusive lock: a write statement takes its
    /// row locks after its target scan, so the scan has finished by then. The probe owner is one no
    /// transaction uses, and gives back any lock it gets at once.
    /// </summary>
    private static async Task WaitUntilRowLockIsHeld(SqlDatabase database, SqlRowId location)
    {
        var locks = database.Coordinator.LockManager;
        var probe = new TransactionSequence(ulong.MaxValue);
        var resource = SqlRowVersions.Lock(Table(database), location);
        var timeout = TestTimeout.Token();

        while (locks.TryAcquire(probe, resource, LockMode.Shared))
        {
            locks.ReleaseAll(probe);
            await Task.Delay(TimeSpan.FromMilliseconds(5), timeout);
        }
    }

    private static byte[] Patched(byte[] record, int offset, byte value)
    {
        byte[] patched = record.ToArray();
        patched[offset] = value;
        return patched;
    }

    /// <summary>
    /// Evicts a page from the data storage's buffer pool: the pool shrinks to one frame, which
    /// another page then takes, and grows back. A dirty page is written back first.
    /// </summary>
    private static void Evict(SqlDatabase database, PageId pageId, Action? releaseCompetingPin = null)
    {
        var storage = database.DataStorage;
        var other = Enumerable.Range(1, (int)storage.PageManager.PageCount - 1)
            .Select(page => (PageId)(long)page)
            .First(page => page != pageId && storage.FreeSpaceMap.IsAllocated(page));
        int capacity = storage.BufferPoolCapacity;
        try
        {
            storage.BufferPoolCapacity = 1;
            var timeout = TestTimeout.Token(30);
            // No statement's pin outlives it. SqlVersionPurgeWorker can hold the one frame: after a
            // failed CREATE INDEX its lane pins the abandoned index's pages, one at a time, to free them.
            var worker = database.Engine.Workers.OfType<SqlVersionPurgeWorker>().Single();
            var waiting = new SpinWait();
            while (true)
            {
                timeout.ThrowIfCancellationRequested();
                try
                {
                    using var loaded = storage.PageManager.GetPage(other);
                    break;
                }
                catch (StorageIOException failure) when (failure.Message == "Buffer pool is full and all pages are pinned.")
                {
                    releaseCompetingPin?.Invoke();
                    // Retry after an idle lane too: the worker can start its next batch before the load.
                    worker.WaitForLanes(TimeSpan.FromSeconds(30)).ShouldBeTrue("index reclamation should finish");
                    waiting.SpinOnce();
                }
            }
        }
        finally { storage.BufferPoolCapacity = capacity; }
    }
}
