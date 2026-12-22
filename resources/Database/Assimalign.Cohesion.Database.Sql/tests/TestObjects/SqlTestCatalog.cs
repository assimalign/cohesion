using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

/// <summary>
/// Opens SQL test catalogs and exposes their physical records. Callers own the streams,
/// storage lifetimes, transaction boundaries and durability decisions.
/// </summary>
internal static class SqlTestCatalog
{
    internal const int PrefixLength = 0;
    internal const int PayloadLimit = SlottedPage.MaxRecordSize - PrefixLength;

    internal static SqlStorage Storage(SqlDatabase database) => database.CatalogStorage;
    internal static SqlStorage[] Storages(SqlDatabase database) => [database.DataStorage, Storage(database)];

    internal static SqlStorage CreateStorage(string name)
        => CreateStorage(new MemoryStream(), new MemoryStream(), new MemoryStream(), name);

    internal static SqlStorage CreateStorage(Stream data, Stream journal, Stream backup, string name)
        => SqlStorage.Create(data, journal, backup, name);

    internal static SqlStorage CreateStorage(StorageStream data, StorageStream journal, StorageStream backup, string name)
        => SqlStorage.Create(data, journal, backup, name);

    internal static SqlStorage OpenStorage(Stream data, Stream journal, Stream backup)
        => SqlStorage.Open(data, journal, backup);

    internal static SqlStorage OpenStorage(SqlStorageStrategy strategy, string name)
        => strategy.OpenStorage(name, catalog: true);

    internal static SqlCatalog Open(SqlStorage storage) => SqlCatalog.Open(storage);
    internal static SqlCatalog Open(SqlStorage storage, Collation collation) => SqlCatalog.Open(storage, collation);
    internal static SqlCatalog Open(SqlDatabase database) => Open(Storage(database));

    internal static bool Exists(SqlStorageStrategy strategy, string name) => strategy.StorageExists(name, catalog: true);
    internal static bool DataExists(SqlStorageStrategy strategy, string name) => strategy.StorageExists(name, catalog: false);

    internal static bool MatchesLabel(object? label, string database)
        => Equals(label, database) || Equals(label, DatabaseFileNames.GetCatalogLabel(database));

    internal static void Checkpoint(SqlDatabase database) => Storage(database).Checkpoint();

    internal static IReadOnlyList<PageId> IntentPages(SqlStorage storage, ulong owner) => storage.GetOwnerPages(owner);
    internal static IReadOnlyList<PageId> IntentPages(SqlDatabase database, ulong owner) => IntentPages(Storage(database), owner);
    internal static bool HasIntentPages(SqlDatabase database, ulong owner) => Storage(database).HasOwnerPages(owner);

    internal static Cursor Scan(SqlStorage storage) => new(storage, storage.GetUnitIterator());
    internal static Cursor Scan(SqlDatabase database) => Scan(Storage(database));
    internal static Cursor ScanIntents(SqlStorage storage, ulong owner) => new(storage, storage.GetUnitIterator(owner));

    internal static ReadOnlyMemory<byte> Read(SqlStorage storage, PageId page, int slot) => storage.ReadRow(page, slot)[PrefixLength..];
    internal static bool HasRecord(SqlStorage storage, PageId page, int slot) => storage.TryReadRecord(page, slot, out _);
    internal static ulong Owner(SqlStorage storage, PageId page) => storage.PageManager.GetPageOwner(page);

    // Keep malformed payloads verbatim, including records too short to decode a kind.
    internal static (PageId PageId, int SlotIndex) Insert(SqlStorage storage, ReadOnlySpan<byte> bytes)
        => storage.InsertRow(bytes);

    internal static (PageId PageId, int SlotIndex) Insert(SqlStorage storage, StorageTransaction transaction, ReadOnlySpan<byte> bytes)
        => storage.InsertRow(transaction, bytes);

    internal static (PageId PageId, int SlotIndex) Insert(SqlStorage storage, StorageTransaction transaction, ulong owner, ReadOnlySpan<byte> bytes)
        => storage.InsertRow(transaction, owner, bytes);

    internal static void Update(SqlStorage storage, PageId page, int slot, ReadOnlySpan<byte> bytes)
        => storage.UpdateRow(page, slot, bytes);

    internal static void Update(SqlStorage storage, StorageTransaction transaction, PageId page, int slot, ReadOnlySpan<byte> bytes)
        => storage.UpdateRow(transaction, page, slot, bytes);

    internal static void Delete(SqlStorage storage, StorageTransaction transaction, PageId page, int slot)
        => storage.DeleteRow(transaction, page, slot);

    /// <summary>
    /// Borrows the iterator's current pin until the caller advances or disposes it.
    /// </summary>
    internal readonly struct Cursor : IDisposable
    {
        private readonly SqlStorage _storage;
        private readonly StorageUnitIterator _iterator;

        internal Cursor(SqlStorage storage, StorageUnitIterator iterator)
        {
            _storage = storage;
            _iterator = iterator;
        }

        internal bool MoveNext() => _iterator.MoveNext();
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
        internal ReadOnlyMemory<byte> Data => Bytes[PrefixLength..];
        internal int Kind => new DatabaseKeyReader(Data.Span).ReadInt32();
        internal ulong Owner => SqlTestCatalog.Owner(_storage, PageId);
    }

    /// <summary>
    /// Creates the unmarked files for exercising the database constructor's stamping guard.
    /// </summary>
    internal sealed class UnmarkedDatabase : IDisposable
    {
        private readonly string _name;
        private readonly SqlStorage _data;
        private readonly SqlStorage _catalog;

        internal UnmarkedDatabase(SqlStorageStrategy strategy, string name)
        {
            _name = name;
            _data = strategy.CreateStorage(name, catalog: false);
            try { _catalog = strategy.CreateStorage(name, catalog: true); }
            finally { if (_catalog is null) { _data.Dispose(); } }
        }

        internal SqlCatalog OpenCatalog() => Open(_catalog);
        internal long LastLsn => _catalog.WriteAheadJournal.LastLsn;
        internal SqlDatabase CreateDatabase(SqlDatabaseEngine engine, SqlCatalog catalog, CancellationToken cancellationToken)
            => new(_name, engine, _data, _catalog, catalog, recover: false, cancellationToken);

        public void Dispose()
        {
            try { _catalog.Dispose(); }
            finally { _data.Dispose(); }
        }
    }
}
