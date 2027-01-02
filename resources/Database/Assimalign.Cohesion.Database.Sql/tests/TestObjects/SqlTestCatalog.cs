using System;
using System.IO;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

/// <summary>
/// Opens SQL test catalogs and exposes their physical records. Callers own the streams,
/// storage lifetimes, transaction boundaries and durability decisions.
/// </summary>
internal static class SqlTestCatalog
{
    internal const int PrefixLength = RecordVersionStamp.HeaderSize;
    internal const int PayloadLimit = SlottedPage.MaxRecordSize - PrefixLength;

    internal static SqlStorage Storage(SqlDatabase database) => database.DataStorage;

    internal static SqlStorage CreateStorage(string name)
        => CreateStorage(new MemoryStream(), new MemoryStream(), new MemoryStream(), name);

    internal static SqlStorage CreateStorage(Stream data, Stream journal, Stream backup, string name)
        => SqlStorage.Create(data, journal, backup, name);

    internal static SqlStorage CreateStorage(StorageStream data, StorageStream journal, StorageStream backup, string name)
        => SqlStorage.Create(data, journal, backup, name);

    // Recovery and close can append to the journal supplied by a test.
    internal static MemoryStream CopyJournal(byte[] bytes)
    {
        var copy = new MemoryStream(bytes.Length);
        copy.Write(bytes);
        copy.Position = 0;
        return copy;
    }

    internal static SqlStorage OpenStorage(Stream data, Stream journal, Stream backup)
        => SqlStorage.Open(data, journal, backup);

    internal static SqlStorage OpenStorage(SqlStorageStrategy strategy, string name)
        => strategy.OpenStorage(name);

    /// <summary>
    /// Opens the three files in <paramref name="directory"/> without the engine's format check.
    /// </summary>
    internal static SqlStorage OpenStorage(string directory)
        => SqlStorage.Open(
            StorageStream.FromFile(Path.Combine(directory, "sql.dat"), FileMode.Open, FileShare.Read),
            StorageStream.FromFile(Path.Combine(directory, "sql.log"), FileMode.Open, FileShare.Read),
            StorageStream.FromFile(Path.Combine(directory, "sql.bak"), FileMode.Open, FileShare.Read), checkpointOnOpen: false);

    internal static SqlCatalog Open(SqlStorage storage) => SqlCatalog.Open(storage);

    internal static SqlCatalog Open(SqlStorage storage, Collation collation)
    {
        var catalog = Open(storage);
        catalog.InitializeDefaultCollation(collation);
        return catalog;
    }

    internal static SqlCatalog Open(SqlDatabase database) => Open(Storage(database));

    internal static bool Exists(SqlStorageStrategy strategy, string name) => strategy.StorageExists(name);

    internal static bool MatchesLabel(object? label, string database)
        => Equals(label, database);

    internal static int IntentCount(SqlStorage storage, ulong owner)
    {
        int count = 0;
        using var intents = ScanIntents(storage, owner);
        while (intents.MoveNext()) { count++; }
        return count;
    }

    internal static int IntentCount(SqlDatabase database, ulong owner) => IntentCount(Storage(database), owner);

    internal static bool HasIntent(SqlDatabase database, ulong owner)
    {
        using var intents = ScanIntents(Storage(database), owner);
        return intents.MoveNext();
    }

    internal static Cursor Scan(SqlStorage storage) => new(storage, storage.GetUnitIterator(SqlStorage.CatalogOwner));
    internal static Cursor Scan(SqlDatabase database) => Scan(Storage(database));
    internal static Cursor ScanIntents(SqlStorage storage, ulong owner)
        => new(storage, storage.GetUnitIterator(SqlStorage.CatalogOwner), owner);

    internal static bool HasRecord(SqlStorage storage, PageId page, int slot)
        => storage.TryReadRecord(page, slot, SqlStorage.CatalogOwner, out _);
    internal static ulong Owner(SqlStorage storage, PageId page) => storage.PageManager.GetPageOwner(page);

    // Keep malformed payloads verbatim, including records too short to decode a kind.
    internal static (PageId PageId, int SlotIndex) Insert(SqlStorage storage, ReadOnlySpan<byte> bytes)
    {
        using var transaction = storage.BeginTransaction();
        var location = Insert(storage, transaction, bytes);
        transaction.Commit();
        return location;
    }

    internal static (PageId PageId, int SlotIndex) Insert(SqlStorage storage, StorageTransaction transaction, ReadOnlySpan<byte> bytes)
        => storage.WriteCatalogRecord(transaction, null, bytes);

    internal static void Update(SqlStorage storage, PageId page, int slot, ReadOnlySpan<byte> bytes)
    {
        using var transaction = storage.BeginTransaction();
        Update(storage, transaction, page, slot, bytes);
        transaction.Commit();
    }

    internal static void Update(SqlStorage storage, StorageTransaction transaction, PageId page, int slot, ReadOnlySpan<byte> bytes)
        => storage.WriteCatalogRecord(transaction, (page, slot), bytes);

    internal static void Delete(SqlStorage storage, StorageTransaction transaction, PageId page, int slot)
        => storage.DeleteCatalogRecord(transaction, page, slot);

    /// <summary>
    /// Borrows the iterator's current pin until the caller advances or disposes it.
    /// </summary>
    internal readonly struct Cursor : IDisposable
    {
        private readonly SqlStorage _storage;
        private readonly StorageUnitIterator _iterator;
        private readonly ulong? _intentOwner;

        internal Cursor(SqlStorage storage, StorageUnitIterator iterator, ulong? intentOwner = null)
        {
            _storage = storage;
            _iterator = iterator;
            _intentOwner = intentOwner;
        }

        internal bool MoveNext()
        {
            if (_intentOwner is not { } owner) { return _iterator.MoveNext(); }
            while (_iterator.MoveNext())
            {
                var reader = new DatabaseKeyReader(Current.Data.Span);
                if (reader.ReadInt32() == SqlReclamationRecord.Kind && (ulong)reader.ReadInt64() == owner) { return true; }
            }
            return false;
        }

        internal Record Current => new(_storage, _iterator.Current);
        public void Dispose() => _iterator.Dispose();
    }

    /// <summary>
    /// A slot snapshot. Decode the kind and read the page owner only when the test asks.
    /// </summary>
    internal readonly struct Record
    {
        private readonly SqlStorage _storage;
        private readonly StorageUnit _unit;

        internal Record(SqlStorage storage, StorageUnit unit)
        {
            _storage = storage;
            _unit = unit;
        }

        internal PageId PageId => _unit.PageId;
        internal int SlotIndex => _unit.SlotIndex;
        internal ReadOnlyMemory<byte> Bytes => _unit.Data;
        internal ReadOnlyMemory<byte> Data => SqlStorage.CatalogPayload(Bytes);
        internal int Kind => new DatabaseKeyReader(Data.Span).ReadInt32();
        internal ulong Owner => SqlTestCatalog.Owner(_storage, PageId);
    }
}
