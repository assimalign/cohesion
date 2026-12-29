using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

/// <summary>
/// One database with one session for tests of values stored outside their rows. It counts the reads
/// of stored values and shows how many chunks and pages a table's values take.
/// </summary>
internal sealed class LargeValueDatabase : IAsyncDisposable
{
    private int _reads;
    private string? _directory;

    private LargeValueDatabase(SqlDatabaseEngine engine, SqlDatabase database, SqlDatabaseSession session)
    {
        Engine = engine;
        Database = database;
        Session = session;
        database.DataStorage.LargeValueReading = _ => Interlocked.Increment(ref _reads);
    }

    internal SqlDatabaseEngine Engine { get; }

    internal SqlDatabase Database { get; }

    internal SqlDatabaseSession Session { get; }

    /// <summary>
    /// Gets the pages of the database that are in use, whoever owns them.
    /// </summary>
    internal long UsedPages => Database.DataStorage.PageManager.PageCount - Database.DataStorage.PageManager.FreePageCount;

    /// <summary>
    /// Gets the files a spilling database's statements left in its directory.
    /// </summary>
    internal int SpillFiles => Directory.Exists(_directory) ? Directory.GetFiles(_directory, "*.ctmp").Length : 0;

    internal static async Task<LargeValueDatabase> CreateAsync(SqlDatabaseEngineOptions? options = null)
    {
        options ??= new();
        // The tests purge themselves, so that a count never meets the worker's pass.
        options.MaintenanceInterval = TimeSpan.FromHours(1);
        var engine = SqlDatabaseEngine.Create("large-values", options);
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        return new(engine, database, await database.CreateSessionAsync(CancellationToken.None));
    }

    /// <summary>
    /// Creates a database whose statements have little memory and a directory to spill to.
    /// </summary>
    internal static async Task<LargeValueDatabase> CreateSpillingAsync(long budget, int? undoMemory = null)
    {
        string directory = NewDirectory();
        var database = await CreateAsync(new()
        {
            StatementMemoryBudget = budget, TempDirectory = directory, TempSpaceQuota = 1L << 30, StatementTempSpaceQuota = 1L << 28,
            UndoMemoryLimit = undoMemory,
        });
        database._directory = directory;
        return database;
    }

    /// <summary>
    /// Creates a database that keeps few of its pages in memory, so that the memory in use is
    /// mostly the statement's.
    /// </summary>
    internal static async Task<LargeValueDatabase> CreateInFilesAsync(long budget)
    {
        string directory = NewDirectory();
        var database = await CreateAsync(new() { StatementMemoryBudget = budget, RootPath = directory, BufferPoolCapacity = 1024 * 1024 });
        database._directory = directory;
        return database;
    }

    internal static async Task<LargeValueDatabase> OpenAsync(SqlDatabaseEngineOptions options)
    {
        options.MaintenanceInterval = TimeSpan.FromHours(1);
        var engine = SqlDatabaseEngine.Create("large-values", options);
        var database = await engine.OpenDatabaseAsync("db", CancellationToken.None);
        return new(engine, database, await database.CreateSessionAsync(CancellationToken.None));
    }

    private static string NewDirectory() => Path.Combine(Path.GetTempPath(), "sql-large-values-" + Guid.NewGuid().ToString("N"));

    internal static string Text(int length, int seed = 1)
    {
        var random = new Random(seed);
        var text = new StringBuilder(length);
        while (text.Length < length) { text.Append((char)random.Next('a', 'z' + 1)); }
        return text.ToString();
    }

    internal static byte[] Bytes(int length, int seed = 1)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    internal async Task ExecuteAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        var result = await Session.ExecuteAsync(sql, parameters.ToDictionary(item => item.Name, item => item.Value), CancellationToken.None);
        if (result is IAsyncDisposable disposable) { await disposable.DisposeAsync(); }
    }

    /// <summary>
    /// Runs a statement of any kind and reads its rows when it has some.
    /// </summary>
    internal async Task ExecuteOrReadAsync(string sql)
    {
        var result = await Session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
        if (result is DatabaseResultSet rows)
        {
            await using (rows) { await SqlT1ScalarTests.ReadAsync(rows); }
        }
    }

    internal Task<List<object?[]>> RowsAsync(string sql, params (string Name, object? Value)[] parameters)
        => RowsAsync(Session, sql, parameters);

    internal static async Task<List<object?[]>> RowsAsync(SqlDatabaseSession session, string sql, params (string Name, object? Value)[] parameters)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql,
            parameters.ToDictionary(item => item.Name, item => item.Value), CancellationToken.None);
        return await SqlT1ScalarTests.ReadAsync(result);
    }

    /// <summary>
    /// Counts the stored values that a piece of work reads.
    /// </summary>
    internal async Task<int> CountReadsAsync(Func<Task> work)
    {
        int before = Volatile.Read(ref _reads);
        await work();
        return Volatile.Read(ref _reads) - before;
    }

    internal SqlCatalogTable Table(string name) => Database.Catalog.Tables.Single(table => table.Name == name);

    internal int Chunks(string table) => Chunks(Table(table).ObjectId);

    internal int Chunks(ulong tableObjectId)
    {
        int count = 0;
        using var chunks = Database.DataStorage.GetUnitIterator(SqlStorage.LargeValueOwner(tableObjectId));
        while (chunks.MoveNext()) { count++; }
        return count;
    }

    internal int Pages(string table) => Pages(Table(table).ObjectId);

    internal int Pages(ulong tableObjectId)
        => Database.DataStorage.GetOwnerPages(SqlStorage.LargeValueOwner(tableObjectId)).Count();

    /// <summary>
    /// Removes one chunk behind the engine's back.
    /// </summary>
    internal void RemoveChunk(ulong location)
    {
        var (page, slot) = SqlStorage.UnpackLocation(location);
        using var bracket = Database.DataStorage.BeginTransaction();
        Database.DataStorage.DeleteRow(bracket, page, slot);
        bracket.Commit();
    }

    /// <summary>
    /// Writes the last chunk of a value again behind the engine's back.
    /// </summary>
    internal void ChangeLastChunk(ulong location, Func<byte[], byte[]> change)
    {
        while (true)
        {
            var (page, slot) = SqlStorage.UnpackLocation(location);
            byte[] chunk = Database.DataStorage.ReadRow(page, slot).ToArray();
            location = BinaryPrimitives.ReadUInt64LittleEndian(chunk.AsSpan(24));
            if (location != 0) { continue; }
            using var bracket = Database.DataStorage.BeginTransaction();
            Database.DataStorage.UpdateRow(bracket, page, slot, change(chunk));
            bracket.Commit();
            return;
        }
    }

    internal void Purge() => Database.Coordinator.RunVersionPurgePass(CancellationToken.None);

    public async ValueTask DisposeAsync()
    {
        await Session.DisposeAsync();
        await Engine.DisposeAsync();
        if (Directory.Exists(_directory)) { Directory.Delete(_directory, recursive: true); }
    }
}
