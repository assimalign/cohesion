using System;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Blob;
using Assimalign.Cohesion.Database.Documents;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Storage.FormatProbeFixture;

internal static class Program
{
    private const string graphStorageType = "Assimalign.Cohesion.Database.Graph.Internal.GraphStorage, Assimalign.Cohesion.Database.Graph";

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Open")]
    [return: UnsafeAccessorType(graphStorageType)]
    private static extern object OpenGraph([UnsafeAccessorType(graphStorageType)] object? type,
        StorageStream data, StorageStream journal, StorageStream backup, bool checkpointOnOpen, StorageCommitDurability? durability,
        [UnsafeAccessorType($"System.Action`1[[{graphStorageType}]]")] object? validate);

    private const string documentStorageType = "Assimalign.Cohesion.Database.Documents.Internal.DocumentStorage, Assimalign.Cohesion.Database.Documents";

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Open")]
    [return: UnsafeAccessorType(documentStorageType)]
    private static extern object OpenDocument([UnsafeAccessorType(documentStorageType)] object? type,
        StorageStream data, StorageStream journal, StorageStream backup, bool checkpointOnOpen, StorageCommitDurability? durability,
        [UnsafeAccessorType($"System.Action`1[[{documentStorageType}]]")] object? validate);

    private const string blobStorageType = "Assimalign.Cohesion.Database.Blob.Internal.BlobStorage, Assimalign.Cohesion.Database.Blob";

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Open")]
    [return: UnsafeAccessorType(blobStorageType)]
    private static extern object OpenBlob([UnsafeAccessorType(blobStorageType)] object? type,
        StorageStream data, StorageStream journal, StorageStream backup, bool checkpointOnOpen, StorageCommitDurability? durability,
        [UnsafeAccessorType($"System.Action`1[[{blobStorageType}]]")] object? validate);

    private const string sqlStorageType = "Assimalign.Cohesion.Database.Sql.Internal.SqlStorage, Assimalign.Cohesion.Database.Sql";

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Open")]
    [return: UnsafeAccessorType(sqlStorageType)]
    private static extern object OpenSql([UnsafeAccessorType(sqlStorageType)] object? type,
        StorageStream data, StorageStream journal, StorageStream backup, bool checkpointOnOpen, StorageCommitDurability? durability,
        CancellationToken cancellationToken, [UnsafeAccessorType($"System.Action`1[[{sqlStorageType}]]")] object? validate);

    private const string keyValueStorageType = "Assimalign.Cohesion.Database.KeyValuePair.Internal.KeyValueStorage, Assimalign.Cohesion.Database.KeyValuePair";

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Open")]
    [return: UnsafeAccessorType(keyValueStorageType)]
    private static extern object OpenKeyValue([UnsafeAccessorType(keyValueStorageType)] object? type,
        StorageStream data, StorageStream journal, StorageStream backup, bool checkpointOnOpen, StorageCommitDurability? durability,
        CancellationToken cancellationToken, [UnsafeAccessorType($"System.Action`1[[{keyValueStorageType}]]")] object? validate);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "InsertRecord")]
    private static extern (PageId PageId, int SlotIndex) InsertRecord(Storage storage, StorageTransaction transaction, ReadOnlySpan<byte> data);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "UpdateRecord")]
    private static extern void UpdateRecord(Storage storage, StorageTransaction transaction, PageId pageId, int slotIndex, ReadOnlySpan<byte> data);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_TempSpace")]
    private static extern StorageTempSpace? TempSpace(SqlDatabaseEngine engine);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Coordinator")]
    private static extern TransactionCoordinator Coordinator(SqlDatabase database);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "set_ObserveHashSpill")]
    private static extern void ObserveHashSpill(
        [UnsafeAccessorType("Assimalign.Cohesion.Database.Sql.Internal.SqlPlanExecutor, Assimalign.Cohesion.Database.Sql")] object? executor,
        Action<string, long> observe);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_BeforePageRead")]
    private static extern void BeforeRead(StorageTempSpace space, Action action);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_BeforePageWrite")]
    private static extern void BeforeWrite(StorageTempSpace space, Action action);

    private static async Task SqlJoinOwnerStopAsync(string root, string phase)
    {
        using var entered = new ManualResetEventSlim();
        using var stop = new ManualResetEventSlim();
        bool armed = false;
        var builder = SqlDatabaseEngine.CreateBuilder("join-owner-stop");
        builder.Options.RootPath = root; builder.Options.StatementMemoryBudget = 262144;
        builder.Options.StatementTempSpaceQuota = 67108864; builder.Options.CheckpointJournalSize = 65536;
        builder.Functions.Add(SqlScalarFunction.Create("wait_index", (long value) =>
        {
            if (armed) { entered.Set(); stop.Wait(); }
            return value;
        }, volatility: SqlFunctionVolatility.Immutable));
        var engine = await builder.BuildAsync();
        var database = await engine.CreateDatabaseAsync("db");
        var session = await database.CreateSessionAsync();
        foreach (string table in new[] { "jl", "jr" })
        {
            await session.ExecuteAsync($"CREATE TABLE {table}(id INT,payload TEXT)");
            for (int first = 0; first < 2500; first += 100)
            { await session.ExecuteAsync($"INSERT INTO {table} VALUES" + string.Join(',', Enumerable.Range(first, 100).Select(i => $"({i},'{new string('x', 512)}')"))); }
        }
        await session.ExecuteAsync("CREATE TABLE stable(id INT PRIMARY KEY,v INT)");
        await session.ExecuteAsync("INSERT INTO stable VALUES" + string.Join(',', Enumerable.Range(0, 512).Select(i => $"({i},{i})")));
        await session.ExecuteAsync("CREATE INDEX retiring ON stable(v)");
        var pin = await Coordinator(database).BeginSnapshotPinAsync();
        Task? build = null;
        if (phase == "build")
        {
            armed = true;
            build = Task.Run(async () =>
            {
                var writer = await database.CreateSessionAsync();
                await writer.ExecuteAsync("CREATE INDEX building ON stable(v) WHERE wait_index(v)>=0");
                GC.KeepAlive(writer);
            });
            var waiting = Task.Run(entered.Wait);
            if (await Task.WhenAny(waiting, build) == build)
            {
                await build;
                throw new InvalidOperationException("index build completed before its pause");
            }
            await waiting;
        }
        else { await session.ExecuteAsync("DROP INDEX retiring ON stable"); }
        if (phase == "seal")
        {
            ObserveHashSpill(null, (stage, _) =>
            {
                if (stage != "join-seal") { return; }
                // Wait for merge input and several writes, past the last arena flush.
                bool reading = false;
                int writes = 0;
                BeforeRead(TempSpace(engine)!, () => reading = true);
                BeforeWrite(TempSpace(engine)!, () =>
                {
                    if (!reading || ++writes != 3) { return; }
                    Console.WriteLine("SQL_JOIN_SEAL_READY"); Console.Out.Flush();
                    stop.Wait();
                });
            });
        }
        var result = (DatabaseResultSet)await session.ExecuteAsync("SELECT l.id,r.payload FROM jl l FULL JOIN jr r ON l.id=r.id ORDER BY l.id");
        await using var reader = result.GetRowsAsync().GetAsyncEnumerator();
        if (!await reader.MoveNextAsync()) { throw new InvalidOperationException("missing join result"); }
        Console.WriteLine("SQL_JOIN_OWNER_READY"); Console.Out.Flush();
        await Task.Delay(Timeout.InfiniteTimeSpan);
        GC.KeepAlive(build); GC.KeepAlive(pin); GC.KeepAlive(result); GC.KeepAlive(session); GC.KeepAlive(engine);
    }

    private static async Task TempLeaseProbeAsync(string root)
    {
        string temp = Path.Combine(root, ".cohesion-temp"); CreateTempDirectory(temp);
        string orphan = Path.Combine(temp, "cohesion-00000000000000000000000000000001.ctmp"); File.WriteAllBytes(orphan, [1]);
        using var events = new TempWarnings();
        await using (var seed = SqlDatabaseEngine.Create("seed", new() { RootPath = root, CheckpointJournalSize = 65536 }))
        { await seed.CreateDatabaseAsync("online", CancellationToken.None); }
        await using var engine = SqlDatabaseEngine.Create("reopen", new() { RootPath = root, CheckpointJournalSize = 65536 });
        await engine.OpenDatabaseAsync("online", CancellationToken.None);
        using var statement = TempSpace(engine)!.CreateStatement(8192);
        try
        {
            using var run = statement.CreateRun(); run.Append([1]); run.Seal();
            if (!OperatingSystem.IsWindows()) { throw new InvalidOperationException("disabled locking admitted a run"); }
            Console.WriteLine("TEMP_LEASE_OK online");
        }
        catch (StorageTempException error) when (!OperatingSystem.IsWindows())
        {
            if (error.Code != "CK05005" || events.Warnings < 2 || !File.Exists(orphan))
            { throw new InvalidOperationException("missing coded refusal, warning or orphan"); }
            Console.WriteLine("TEMP_LEASE_REFUSED CK05005 online warnings=" + events.Warnings);
            Console.WriteLine(error.InnerException!.Message);
        }
    }
    private sealed class TempWarnings : EventListener
    {
        public int Warnings;
        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "Assimalign.Cohesion.Database.Storage") { EnableEvents(source, EventLevel.Warning); }
        }
        protected override void OnEventWritten(EventWrittenEventArgs data)
        { if (data.EventId == 23) { Interlocked.Increment(ref Warnings); } }
    }

    private static void CreateTempDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) { Directory.CreateDirectory(path); }
        else { Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    private static async Task SqlSpillStopAsync(string root, bool unordered)
    {
        var engine = SqlDatabaseEngine.Create("spill-stop", new() { RootPath = root, StatementMemoryBudget = 262144, CheckpointJournalSize = 65536 });
        var database = await engine.CreateDatabaseAsync("db");
        var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(id INT)");
        for (int first = 0; first < 4000; first += 200)
        { await session.ExecuteAsync("INSERT INTO t VALUES" + string.Join(',', Enumerable.Range(first,200).Select(i => $"({i})"))); }
        var result = (DatabaseResultSet)await session.ExecuteAsync(unordered ? "SELECT id FROM t" : "SELECT id FROM t ORDER BY id DESC");
        await using var reader = result.GetRowsAsync().GetAsyncEnumerator();
        if (!await reader.MoveNextAsync()) { throw new InvalidOperationException("missing spilled row"); }
        Console.WriteLine("SQL_SPILL_READY"); Console.Out.Flush();
        await Task.Delay(Timeout.InfiniteTimeSpan);
        GC.KeepAlive(result); GC.KeepAlive(session); GC.KeepAlive(engine);
    }

    private static async Task SqlTableAsStopAsync(string root, bool copying)
    {
        bool armed = false;
        int calls = 0;
        var builder = SqlDatabaseEngine.CreateBuilder("ctas-stop");
        builder.Options.RootPath = root; builder.Options.StatementMemoryBudget = 262144;
        builder.Options.CheckpointJournalSize = 65536;
        builder.Functions.Add(SqlScalarFunction.Create("probe", (long value) =>
        {
            // Domain assignment observes the copy; projection observes sort input.
            if (armed && ++calls == (copying ? 65 : 3000))
            {
                Console.WriteLine("SQL_CTAS_READY"); Console.Out.Flush();
                Thread.Sleep(Timeout.Infinite);
            }
            return value;
        }, volatility: SqlFunctionVolatility.Immutable));
        var engine = await builder.BuildAsync();
        var database = await engine.CreateDatabaseAsync("db");
        var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE DOMAIN observed AS BIGINT CHECK(probe(VALUE)>=0)");
        await session.ExecuteAsync("CREATE TABLE t(id observed)");
        for (int first = 0; first < 4000; first += 200)
        { await session.ExecuteAsync("INSERT INTO t VALUES" + string.Join(',', Enumerable.Range(first, 200).Select(i => $"({i})"))); }
        armed = true;
        await session.ExecuteAsync(copying ? "CREATE TABLE archive AS SELECT id FROM t ORDER BY id DESC"
            : "CREATE TABLE archive AS SELECT probe(id) AS id FROM t ORDER BY id DESC");
        throw new InvalidOperationException("CTAS stop probe was not exercised");
    }

    // Stop in the consumer, after it has obtained a row from the spilled operator.
    // The parent kills this process without allowing a statement or engine finally.
    private static async Task StopDuringIndexedSpillAsync(string root, string operation)
    {
        var builder = SqlDatabaseEngine.CreateBuilder("indexed-stop");
        builder.Options.RootPath = root;
        builder.Options.StatementMemoryBudget = 262144;
        builder.Options.StatementTempSpaceQuota = 67108864;
        using var stopped = new ManualResetEventSlim();
        builder.Functions.Add(SqlScalarFunction.Create("observe_row", (long value) =>
        {
            if (value >= 3000 && Directory.EnumerateFiles(Path.Combine(root, ".cohesion-temp"), "*.ctmp").Any())
            {
                Console.WriteLine("SQL_INDEXED_SPILL_READY");
                Console.Out.Flush();
                stopped.Wait();
            }
            return value;
        }));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE stable(id BIGINT)");
        for (int first = 0; first < 4096; first += 128)
        {
            await session.ExecuteAsync("INSERT INTO stable VALUES " + string.Join(',', Enumerable.Range(first, 128).Select(i => $"({i})")));
        }
        string sql = operation == "membership"
            ? "SELECT observe_row(id) FROM stable WHERE id IN (SELECT id FROM stable)"
            : "WITH RECURSIVE r(n) AS (SELECT CAST(1 AS BIGINT) UNION SELECT n+1 FROM r WHERE n<4096) SELECT COUNT(observe_row(n)) FROM r";
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql);
    }

    private static async Task Main(string[] args)
    {
        if (args[0] == "sql-indexed-spill-stop") { await StopDuringIndexedSpillAsync(args[1], args[2]); return; }
        if (args[0] is "sql-spill-stop" or "sql-output-stop") { await SqlSpillStopAsync(args[1], args[0] == "sql-output-stop"); return; }
        if (args[0] == "sql-join-owner-stop") { await SqlJoinOwnerStopAsync(args[1], args[2]); return; }
        if (args[0] == "sql-ctas-sort-stop" || args[0] == "sql-ctas-copy-stop")
        { await SqlTableAsStopAsync(args[1], args[0] == "sql-ctas-copy-stop"); return; }
        if (args[0] == "database-lease-probe") { await DatabaseLeaseProbe.RunAsync(args[1], args[2]); return; }
        if (args[0] == "database-open-probe") { await DatabaseLeaseProbe.OpenAsync(args[1], args[2], args[3] == "declare"); return; }
        if (args[0] == "temp-lease-probe") { await TempLeaseProbeAsync(args[1]); return; }
        // This process deliberately exits with live physical brackets. Never dispose them before Exit.
        string model = args[0];
        string root = args[1];
        bool clean = args[2].StartsWith("clean-", StringComparison.Ordinal);
        string mode = clean ? args[2][6..] : args[2];
        bool legacy = mode is "legacy" or "legacy-index2" or "legacy-index3";
        string directory = Path.Combine(root, "probe");
        long? preparedRoot = null;
        switch (model)
        {
            case "Graph":
                await using (var engine = GraphDatabaseEngine.Create("seed", new() { RootPath = root }))
                { var database = await engine.CreateDatabaseAsync("probe", CancellationToken.None);
                  await using var session = await database.CreateSessionAsync(CancellationToken.None);
                  await session.ExecuteAsync("INSERT (:Seed {value:7})", cancellationToken: CancellationToken.None);
                  await session.ExecuteAsync("CREATE INDEX by_value FOR (n:Seed) ON (n.value)", cancellationToken: CancellationToken.None); }
                break;
            case "Documents":
                await using (var engine = DocumentDatabaseEngine.Create("seed", new() { RootPath = root }))
                { var database = await engine.CreateDatabaseAsync("probe", CancellationToken.None);
                  await using var session = await database.CreateSessionAsync(CancellationToken.None);
                  await session.ExecuteAsync("CREATE COLLECTION items", cancellationToken: CancellationToken.None);
                  await session.ExecuteAsync("CREATE INDEX by_score ON items (score)", cancellationToken: CancellationToken.None); }
                break;
            case "Blob":
                await using (var engine = BlobDatabaseEngine.Create("seed", new() { RootPath = root }))
                { await engine.CreateDatabaseAsync("probe", CancellationToken.None); }
                break;
            case "Sql":
            case "KeyValuePair":
                // The model tests supply a checkpointed sentinel, marker and registered root.
                preparedRoot = long.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(model));
        }

        StorageStream Open(string set, string extension) => StorageStream.FromFile(Path.Combine(directory, set + extension), FileMode.Open, FileShare.Read);
        string dataSet = model switch
        {
            "Documents" => "document",
            "KeyValuePair" => "keyvalue",
            _ => model.ToLowerInvariant(),
        };
        if (preparedRoot is null)
        {
            using var prepared = OpenSet(dataSet);
            FormatProbeSentinel.Prepare(prepared, Path.Combine(directory, dataSet + ".page"));
        }

        Storage OpenSet(string set)
        {
            var data = Open(set, ".dat");
            var journal = Open(set, ".log");
            var backup = Open(set, ".bak");
            return (Storage)(model switch
            {
                "Graph" => OpenGraph(null, data, journal, backup, false, null, null),
                "Documents" => OpenDocument(null, data, journal, backup, false, null, null),
                "Blob" => OpenBlob(null, data, journal, backup, false, null, null),
                "Sql" => OpenSql(null, data, journal, backup, false, null, CancellationToken.None, null),
                "KeyValuePair" => OpenKeyValue(null, data, journal, backup, false, null, CancellationToken.None, null),
                _ => throw new ArgumentOutOfRangeException(nameof(model)),
            });
        }

        Storage storage = OpenSet(dataSet);
        if (model == "Sql")
        {
            if (mode == "format34-owner")
            {
                using var bracket = storage.BeginTransaction();
                using (var page = storage.OpenPageForWrite(bracket, (PageId)preparedRoot!.Value))
                { var rootPage = page.Page; rootPage.OwnerId = ulong.MaxValue - 1; page.MarkDirty(); }
                bracket.Commit();
            }
        }
        else if (model != "KeyValuePair")
        {
            byte current = model == "Graph" ? (byte)12 : (byte)2;
            byte[] record = Metadata(legacy ? (model == "Graph" ? (byte)3 : (byte)0) : current);
            using var bracket = storage.BeginTransaction();
            InsertRecord(storage, bracket, record);
            bracket.Commit();
        }
        if (storage.Model == StorageModel.Graph && mode is "entity" or "registration")
        {
            using var records = storage.GetUnitIterator(mode == "entity" ? 2UL : 1UL);
            if (!records.MoveNext()) { throw new InvalidOperationException("Graph seed has no format-gated record."); }
            var unit = records.Current;
            byte[] bytes = unit.Data.ToArray();
            bytes[17] = 4;
            var bracket = storage.BeginTransaction();
            UpdateRecord(storage, bracket, unit.PageId, unit.SlotIndex, bytes);
            bracket.Commit();
        }
        { // Journal each current root too, so a torn format stamp remains recoverable.
            var bracket = storage.BeginTransaction();
            long end = preparedRoot + 1 ?? storage.Data.Length / Page.Size;
            for (long id = preparedRoot ?? 1; id < end; id++)
            {
                using var read = storage.PageManager.GetPage((PageId)id);
                if (read.Page.Type != PageType.Index)
                {
                    if (preparedRoot.HasValue) { throw new InvalidDataException(); }
                    continue;
                }
                using var write = storage.OpenPageForWrite(bracket, (PageId)id);
                if (mode == "index") { write.Page.AsBodySpan()[2] = 1; }
                else if (mode.EndsWith("index2", StringComparison.Ordinal)) { write.Page.AsBodySpan()[2] = 2; }
                else if (mode.EndsWith("index3", StringComparison.Ordinal)) { write.Page.AsBodySpan()[2] = 3; }
                write.MarkDirty();
            }
            bracket.Commit();
        }
        LeaveUncommitted(storage, dataSet);
        Console.WriteLine("SEEDED");
        Environment.Exit(0);

        void LeaveUncommitted(Assimalign.Cohesion.Database.Storage.Storage target, string set)
        {
            if (clean) { target.Checkpoint(); target.Dispose(); return; }
            var committed = target.BeginTransaction();
            using (var page = target.AllocatePageForWrite(committed, PageType.Data, ulong.MaxValue))
            {
                new SlottedPage(page.Page).Initialize();
                page.MarkDirty();
            }
            committed.Commit();
            PageId pageId = (PageId)long.Parse(File.ReadAllText(Path.Combine(directory, set + ".page")), System.Globalization.CultureInfo.InvariantCulture);
            var uncommitted = target.BeginTransaction();
            using (var page = target.OpenPageForWrite(uncommitted, pageId))
            {
                page.Page.AsSpan()[512] = 0x55;
                page.MarkDirty();
            }
            target.PageManager.FlushAll();
            target.Journal.FlushDurable();
            File.WriteAllText(Path.Combine(directory, set + ".page"), ((long)pageId).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        byte[] Metadata(byte version)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
            if (model == "Documents" && (legacy || mode is "index3-index2" or "index3-index3"))
            {
                writer.Write(0UL); writer.Write(0UL); writer.Write((byte)4); writer.Write(legacy ? (byte)2 : (byte)3);
                writer.Write(Guid.NewGuid().ToByteArray()); writer.Write(2); writer.Write("ix"u8);
                writer.Write(1); writer.Write(5); writer.Write("value"u8); writer.Write(false); writer.Write(1UL);
                return stream.ToArray();
            }
            writer.Write(0UL); writer.Write(0UL); writer.Write((byte)1); writer.Write(version);
            writer.Write(Guid.NewGuid().ToByteArray());
            writer.Write(9); writer.Write("committed"u8);
            if (model != "Graph") { writer.Write((byte)0); writer.Write(-1); }
            return stream.ToArray();
        }
    }
}
