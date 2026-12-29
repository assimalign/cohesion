using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlIndexIncludePayloadTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - INCLUDE: all stored types round trip on a populated build and subsequent inserts")]
    public async Task ExecuteAsync_EveryStorageType_ShouldPreserveRowRepresentation()
    {
        await using var engine = SqlDatabaseEngine.Create("include-types", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE DOMAIN score AS INT CHECK(VALUE >= 0)");
        await session.ExecuteAsync("CREATE TABLE t (id INT, i TINYINT, s SMALLINT, n INT, b BIGINT, d NUMERIC(12,3), " +
            "r REAL, f DOUBLE PRECISION, ok BOOLEAN, txt TEXT COLLATE case_insensitive, fixed CHAR(8), bytes BYTEA, dt DATE, " +
            "tm TIME, ts TIMESTAMP, tz TIMESTAMPTZ, span INTERVAL, u UUID, j JSON, jb JSONB, v score)");
        string[] names = ["i", "s", "n", "b", "d", "r", "f", "ok", "txt", "fixed", "bytes", "dt", "tm", "ts", "tz", "span", "u", "j", "jb", "v"];
        object?[] values = [(sbyte)-3, (short)1234, 42, 9223372036854770000L, -123.450m, -0.25f, 1.23456789e-18, true,
            "ÄbC", "abc", new byte[] { 0, 1, 255 }, new DateOnly(2026, 10, 31), new TimeOnly(12, 34, 56).Add(TimeSpan.FromTicks(3)),
            new DateTime(2026, 10, 31, 12, 34, 56, DateTimeKind.Utc), new DateTimeOffset(2026, 10, 31, 12, 34, 56, TimeSpan.FromHours(-4)),
            TimeSpan.FromTicks(-12345678), Guid.Parse("01234567-89ab-cdef-0123-456789abcdef"), "{\"s\":\"é\"}", Encoding.UTF8.GetBytes("[1,null]"), 37];
        var parameters = names.Select((name, i) => (name, values[i])).ToDictionary(pair => pair.name, pair => pair.Item2);
        string insert = "INSERT INTO t VALUES(@id," + string.Join(',', names.Select(name => "@" + name)) + ")";
        parameters["id"] = 1;
        await session.ExecuteAsync(insert, parameters);
        await session.ExecuteAsync("CREATE INDEX ix ON t(id) INCLUDE(" + string.Join(',', names.Reverse()) + ")");
        parameters["id"] = 2;
        parameters["txt"] = "";
        parameters["bytes"] = Array.Empty<byte>();
        await session.ExecuteAsync(insert, parameters);
        await session.ExecuteAsync("INSERT INTO t(id) VALUES(3)");

        await using var tx = await session.BeginTransactionAsync(IsolationLevel.Snapshot);
        (await CheckVisibleAsync(database, tx.Context.Snapshot, "ix", names.Reverse().ToArray())).Count.ShouldBe(3);
        CheckPhysical(database, "ix", names.Reverse().ToArray()).ShouldBe(3);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - INCLUDE: MVCC payloads agree with heap versions across updates, savepoints, aborts and pruning")]
    public async Task ExecuteAsync_MixedWriters_ShouldMatchHeapVersionsAtBothSnapshots()
    {
        await using var engine = SqlDatabaseEngine.Create("include-mvcc", new() { MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("db");
        await using var writer = await database.CreateSessionAsync();
        await using var first = await database.CreateSessionAsync();
        await using var second = await database.CreateSessionAsync();
        await writer.ExecuteAsync("CREATE TABLE t(id INT,k INT,v TEXT)");
        await writer.ExecuteAsync("CREATE INDEX ix ON t(k) INCLUDE(v,id)");
        await writer.ExecuteAsync("INSERT INTO t VALUES" + string.Join(',', Enumerable.Range(1, 16).Select(i => $"({i},{i % 3},'initial')")));
        await using var oldest = await first.BeginTransactionAsync(IsolationLevel.Snapshot);
        await writer.ExecuteAsync("UPDATE t SET v='payload only' WHERE id=1");
        await using var middle = await second.BeginTransactionAsync(IsolationLevel.Snapshot);
        var random = new Random(1739);
        int next = 16;
        string[] projection = ["v", "id"];
        for (int iteration = 0; iteration < 36; iteration++)
        {
            await using var tx = await writer.BeginTransactionAsync();
            int id = random.Next(1, next + 1);
            await writer.ExecuteAsync($"UPDATE t SET k={random.Next(5)} WHERE id={id}");
            await writer.ExecuteAsync("SAVEPOINT s");
            int added = ++next;
            string value = iteration % 3 == 0 ? "NULL" : iteration % 3 == 1 ? "''" : $"'v{iteration}'";
            await writer.ExecuteAsync($"INSERT INTO t VALUES({added},2,{value})");
            await writer.ExecuteAsync($"UPDATE t SET v={value} WHERE id={id}");
            await writer.ExecuteAsync($"DELETE FROM t WHERE id={random.Next(1, next + 1)}");
            if (iteration % 4 == 0) { await writer.ExecuteAsync("ROLLBACK TO SAVEPOINT s"); }
            if (iteration % 5 == 0) { await tx.RollbackAsync(); }
            else { await tx.CommitAsync(); }
            if (iteration % 6 == 0)
            {
                await CheckVisibleAsync(database, oldest.Context.Snapshot, "ix", projection);
                await CheckVisibleAsync(database, middle.Context.Snapshot, "ix", projection);
            }
        }

        int before = CheckPhysical(database, "ix", projection);
        database.Coordinator.RunVersionPurgePass(TestTimeout.Token());
        CheckPhysical(database, "ix", projection).ShouldBe(before);
        await CheckVisibleAsync(database, oldest.Context.Snapshot, "ix", projection);
        await CheckVisibleAsync(database, middle.Context.Snapshot, "ix", projection);
        await oldest.RollbackAsync();
        await middle.RollbackAsync();
        database.Coordinator.RunVersionPurgePass(TestTimeout.Token());
        int after = CheckPhysical(database, "ix", projection);
        after.ShouldBeLessThan(before);
        await using var latest = await writer.BeginTransactionAsync();
        (await CheckVisibleAsync(database, latest.Context.Snapshot, "ix", projection)).Count.ShouldBe(after);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - INCLUDE: uniqueness, NULL membership and directed order use only index keys")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_UniqueKeys_ShouldIgnoreIncludedColumns(bool partial)
    {
        await using var engine = SqlDatabaseEngine.Create("include-order", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(id INT,k INT,v TEXT,active BOOLEAN)");
        string filter = partial ? " WHERE active" : "";
        await session.ExecuteAsync("CREATE INDEX plain ON t(k DESC NULLS FIRST)" + filter);
        await session.ExecuteAsync("CREATE UNIQUE INDEX ix ON t(k DESC NULLS FIRST) INCLUDE(v)" + filter);
        await session.ExecuteAsync("INSERT INTO t VALUES (1,3,'same',TRUE),(2,1,'same',TRUE),(3,NULL,'x',TRUE)");
        if (partial) { await session.ExecuteAsync("INSERT INTO t VALUES(4,NULL,'y',TRUE),(5,1,'out',FALSE)"); }
        await SqlConstraintAssertions.ThrowAsync(async () => await session.ExecuteAsync("INSERT INTO t VALUES(6,1,'different',TRUE)"));
        await session.ExecuteAsync("UPDATE t SET v='new' WHERE id=4");
        await session.ExecuteAsync("UPDATE t SET active=FALSE WHERE id=3");
        await using var tx = await session.BeginTransactionAsync();
        var included = await CheckVisibleAsync(database, tx.Context.Snapshot, "ix", ["v"], row => !partial || (bool)row[3]!);
        var plain = await CheckVisibleAsync(database, tx.Context.Snapshot, "plain", [], row => !partial || (bool)row[3]!);
        included.ShouldBe(plain);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - INCLUDE: the byte ceiling refuses inserts, updates and populated builds atomically")]
    public async Task ExecuteAsync_PayloadLimit_ShouldKeepPriorRowAndRejectUnbuiltIndex()
    {
        await using var engine = SqlDatabaseEngine.Create("include-size", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(id INT, v TEXT)");
        await session.ExecuteAsync("CREATE INDEX ix ON t(id) INCLUDE(v)");
        var writer = new DatabaseKeyWriter();
        writer.AppendString("", Collation.Binary);
        string full = new('x', 1024 - writer.Length);
        string tooLong = full + "y";
        await session.ExecuteAsync($"INSERT INTO t VALUES(1,'{full}')");
        async Task Refuses(string sql)
        {
            var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(sql));
            error.Diagnostics.ShouldContain(value => value.Code == "CS05042");
            error.Message.ShouldContain("1025");
        }
        await Refuses($"INSERT INTO t VALUES(2,NULL),(3,'{tooLong}')");
        await Refuses($"UPDATE t SET v='{tooLong}'");
        await using (var tx = await session.BeginTransactionAsync())
        {
            (await CheckVisibleAsync(database, tx.Context.Snapshot, "ix", ["v"])).Count.ShouldBe(1);
            await tx.RollbackAsync();
        }
        await session.ExecuteAsync("DROP INDEX ix ON t");
        await session.ExecuteAsync($"INSERT INTO t VALUES(3,'{tooLong}')");
        await Refuses("CREATE INDEX ix ON t(id) INCLUDE(v)");
        database.IndexManager.ExportRegistrations().ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - INCLUDE: suspended populated builds preserve old versions and publish before queued writers resume")]
    public async Task ExecuteAsync_BoundedBuild_ShouldSerializeWritersAndCopyOriginalVersions()
    {
        await using var engine = SqlDatabaseEngine.Create("include-build", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var ddl = await database.CreateSessionAsync();
        await using var reader = await database.CreateSessionAsync();
        await using var writer = await database.CreateSessionAsync();
        await using var unrelated = await database.CreateSessionAsync();
        await ddl.ExecuteAsync("CREATE TABLE t(id INT,k INT,v TEXT)");
        await ddl.ExecuteAsync("CREATE TABLE other_table(k INT)");
        await ddl.ExecuteAsync("INSERT INTO t VALUES" + string.Join(',', Enumerable.Range(0, 150).Select(i => $"({i},{i},'first')")));
        await using var old = await reader.BeginTransactionAsync(IsolationLevel.Snapshot);
        await writer.ExecuteAsync("UPDATE t SET v='second' WHERE id<20");
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var resume = new ManualResetEventSlim();
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ddl.ProvisioningProgress = (processed, _) =>
        {
            if (processed != 64) { return; }
            paused.TrySetResult();
            resume.Wait(guard.Token);
        };
        var build = DedicatedTestTask.Run(async () =>
            await ddl.ExecuteAsync("CREATE INDEX ix ON t(k) INCLUDE(v)", cancellationToken: guard.Token), guard.Token);
        try
        {
            await paused.Task.WaitAsync(guard.Token);
            var queued = writer.ExecuteAsync("UPDATE t SET v='queued' WHERE id=70", cancellationToken: guard.Token).AsTask();
            queued.IsCompleted.ShouldBeFalse();
            await unrelated.ExecuteAsync("INSERT INTO other_table VALUES(1)", cancellationToken: guard.Token);
            resume.Set();
            await build;
            await queued;
        }
        finally
        {
            resume.Set();
            await build;
            ddl.ProvisioningProgress = null;
        }
        await using var current = await ddl.BeginTransactionAsync();
        CheckPhysical(database, "ix", ["v"]).ShouldBe(171);
        (await CheckVisibleAsync(database, old.Context.Snapshot, "ix", ["v"])).Count.ShouldBe(150);
        (await CheckVisibleAsync(database, current.Context.Snapshot, "ix", ["v"])).Count.ShouldBe(150);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - INCLUDE: only payload-bearing writes allocate additional tree pages")]
    public async Task ExecuteAsync_WideIncludedValues_ShouldGrowOnlyTheIndexStoringThem()
    {
        await using var engine = SqlDatabaseEngine.Create("include-cost", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(id INT, v TEXT)");
        await session.ExecuteAsync("CREATE INDEX plain ON t(id)");
        await session.ExecuteAsync("CREATE INDEX ix ON t(id) INCLUDE(v)");
        var registrations = database.IndexManager.ExportRegistrations().ToDictionary(
            item => item.Definition.Name, item => database.IndexManager.PageOwner(item));
        int Pages(string name) => database.DataStorage.GetOwnerIndexPageCount(registrations[name]);
        Pages("plain").ShouldBe(1);
        Pages("ix").ShouldBe(1);
        string text = new('x', 960);
        await session.ExecuteAsync("INSERT INTO t VALUES" + string.Join(',', Enumerable.Range(0, 32).Select(id => $"({id},'{text}')")));

        Pages("plain").ShouldBe(1);
        Pages("ix").ShouldBe(5); // Four full leaves and their root.
        await using var tx = await session.BeginTransactionAsync();
        (await CheckVisibleAsync(database, tx.Context.Snapshot, "plain", [])).Count.ShouldBe(32);
        (await CheckVisibleAsync(database, tx.Context.Snapshot, "ix", ["v"])).Count.ShouldBe(32);
    }

    private static async Task<List<ulong>> CheckVisibleAsync(SqlDatabase database, TransactionSnapshot snapshot,
        string indexName, string[] projection, Func<object?[], bool>? belongs = null)
    {
        database.Catalog.TryGetTable("dbo", "t", out var table).ShouldBeTrue();
        database.IndexManager.TryGetIndex(table.ObjectId, indexName, out var index).ShouldBeTrue();
        var expected = new Dictionary<ulong, object?[]>();
        using (var rows = database.DataStorage.GetUnitIterator(table.ObjectId))
        {
            while (rows.Next(out var row))
            {
                var values = SqlRowCodec.Decode(row.Data.Span, table, out var writer, out var deleter, out _);
                if (snapshot.IsVisible(writer) && (deleter == TransactionSequence.None || !snapshot.IsVisible(deleter)) &&
                    (belongs is null || belongs(values)))
                { expected.Add(SqlRecordLocation.Pack(row.PageId, row.SlotIndex), values); }
            }
        }
        var ordered = new List<ulong>();
        await using var cursor = index.OpenCursor(snapshot, IndexKeyRange.All);
        while (await cursor.MoveNextAsync())
        {
            expected.Remove(cursor.CurrentEntryReference, out var row).ShouldBeTrue();
            CheckProjection(cursor.CurrentPayload.Span, table, projection, row!);
            ordered.Add(cursor.CurrentEntryReference);
        }
        expected.ShouldBeEmpty();
        return ordered;
    }

    // Inspect every retained leaf slot, including versions neither current reader can see.
    // The pinned format-4 offsets also verify that the writer and deleter mirror the exact
    // referenced heap version. There are no concurrent mutations during this physical walk.
    internal static int CheckPhysical(SqlDatabase database, string indexName, string[] projection)
    {
        database.Catalog.TryGetTable("dbo", "t", out var table).ShouldBeTrue();
        var registration = database.IndexManager.ExportRegistrations().Single(value => value.Definition.Name == indexName);
        int entries = 0;
        foreach (var page in database.DataStorage.GetOwnerIndexPages(database.IndexManager.PageOwner(registration)))
        {
            using var handle = database.DataStorage.PageManager.GetPage(page);
            var body = handle.Page.AsBodySpan();
            body[2].ShouldBe((byte)4);
            if (body[3] != 1) { continue; }
            int count = BinaryPrimitives.ReadUInt16LittleEndian(body[4..]);
            for (int i = 0; i < count; i++)
            {
                int offset = BinaryPrimitives.ReadUInt16LittleEndian(body[(32 + 2 * i)..]);
                int header = BinaryPrimitives.ReadUInt16LittleEndian(body[offset..]);
                (header >> 14).ShouldBe(2); // SQL stores the payload and uses step zero.
                offset += 2 + (header & 0x3fff);
                var (rowPage, slot) = SqlRecordLocation.Unpack(BinaryPrimitives.ReadUInt64LittleEndian(body[offset..]));
                database.DataStorage.TryReadRecord(rowPage, slot, table.ObjectId, out var record).ShouldBeTrue();
                var values = SqlRowCodec.Decode(record.Span, table, out var writer, out var deleter, out _);
                BinaryPrimitives.ReadUInt64LittleEndian(body[(offset + 8)..]).ShouldBe(writer.Value);
                BinaryPrimitives.ReadUInt64LittleEndian(body[(offset + 16)..]).ShouldBe(deleter.Value);
                int length = BinaryPrimitives.ReadUInt16LittleEndian(body[(offset + 24)..]);
                CheckProjection(body.Slice(offset + 26, length), table, projection, values);
                entries++;
            }
        }
        return entries;
    }

    private static void CheckProjection(ReadOnlySpan<byte> payload, SqlCatalogTable table, string[] projection, object?[] row)
    {
        var reader = new DatabaseKeyReader(payload);
        foreach (string name in projection)
        {
            int ordinal = SqlPlanExecutor.FindColumnOrdinal(table, name);
            object? actual = DatabaseValueCodec.Read(ref reader);
            switch (row[ordinal])
            {
                case SqlCharacter fixedText: actual.ShouldBe(fixedText.Value); break;
                case SqlJsonbValue jsonb: ((byte[])actual!).ShouldBe(jsonb.Text); break;
                case byte[] bytes: ((byte[])actual!).ShouldBe(bytes); break;
                case DateTimeOffset timestamp: ((DateTimeOffset)actual!).EqualsExact(timestamp).ShouldBeTrue(); break;
                case DateTime date: ((DateTime)actual!).ToBinary().ShouldBe(date.ToBinary()); break;
                default: actual.ShouldBe(row[ordinal]); break;
            }
        }
        reader.IsAtEnd.ShouldBeTrue();
    }
}
