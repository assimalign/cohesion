using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

using Assimalign.Cohesion.Database.KeyValuePair.Internal;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

/// <summary>
/// Opens the real files, failing the first write pin of the single-leaf primary
/// during recovery. The retry sees the original files without injection.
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

    internal InvalidOperationException Failure { get; init; } = new();
    internal KeyValueStorage? Data { get; private set; }

    public override KeyValueStorage OpenStorage(string databaseName, bool resume = false, CancellationToken cancellationToken = default)
    {
        var storage = _files.OpenStorage(databaseName, resume, cancellationToken);
        if (Data is null)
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

    public override KeyValueStorage CreateStorage(string databaseName) => _files.CreateStorage(databaseName);
    public override bool StorageExists(string databaseName) => _files.StorageExists(databaseName);
    public override void DropStorage(string databaseName) => _files.DropStorage(databaseName);
    internal override IEnumerable<DatabaseName> GetDatabaseNames() => _files.GetDatabaseNames();
}
