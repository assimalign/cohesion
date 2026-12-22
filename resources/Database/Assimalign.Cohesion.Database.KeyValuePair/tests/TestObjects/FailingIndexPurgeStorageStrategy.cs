using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.KeyValuePair.Internal;
using Assimalign.Cohesion.Database.KeyValuePair.Storage;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

/// <summary>
/// Opens the real file sets, failing the first write pin of the single-leaf primary
/// during recovery. Probes and the retry see the original files without injection.
/// </summary>
internal sealed class FailingIndexPurgeStorageStrategy : KeyValueStorageStrategy
{
    private readonly FileSystemKeyValueStorageStrategy _files;
    private readonly long _leaf;

    internal FailingIndexPurgeStorageStrategy(string root, long leaf)
    {
        _files = new FileSystemKeyValueStorageStrategy(root, StorageCommitDurability.Synchronous);
        _leaf = leaf;
    }

    internal InvalidOperationException Failure { get; } = new();
    internal KeyValueStorage? Data { get; private set; }
    internal KeyValueStorage? Catalog { get; private set; }

    public override KeyValueStorage OpenStorage(string databaseName, bool catalog, bool readOnly = false)
    {
        var storage = _files.OpenStorage(databaseName, catalog, readOnly);
        if (!readOnly && catalog)
        {
            Catalog ??= storage;
        }
        else if (!readOnly && Data is null)
        {
            Data = storage;
            PagePinnedForWrite(storage) = page =>
            {
                if ((long)page == _leaf) { throw Failure; }
            };
        }
        return storage;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "PagePinnedForWrite")]
    private static extern ref Action<PageId>? PagePinnedForWrite(Database.Storage.Storage storage);

    internal override bool RequiresRecovery(string databaseName, bool catalog) => _files.RequiresRecovery(databaseName, catalog);
    public override KeyValueStorage CreateStorage(string databaseName, bool catalog) => _files.CreateStorage(databaseName, catalog);
    public override bool StorageExists(string databaseName, bool catalog) => _files.StorageExists(databaseName, catalog);
    public override void DropStorage(string databaseName) => _files.DropStorage(databaseName);
    internal override IEnumerable<DatabaseName> GetDatabaseNames() => _files.GetDatabaseNames();
}
