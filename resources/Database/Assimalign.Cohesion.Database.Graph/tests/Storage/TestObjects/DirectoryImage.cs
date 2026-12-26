using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Storage.Tests.TestObjects;

/// <summary>
/// A graph store that can be opened again from its own streams, with a check of the trees that lead to its elements.
/// </summary>
internal sealed class DirectoryImage : IAsyncDisposable
{
    internal static readonly Guid TypeId = Guid.Parse("30000000-0000-0000-0000-000000000001");

    // The latest state, uncommitted writes included.
    private static readonly TransactionSnapshot _latest = new(TransactionSequence.None, TransactionSequence.None, new TransactionSequence(ulong.MaxValue), []);

    private GraphStoreImage _image;

    private DirectoryImage(GraphStoreImage image)
    {
        _image = image;
    }

    internal GraphStorage Storage => _image.Storage;
    internal TransactionCoordinator Coordinator => _image.Coordinator;
    internal GraphStore Store => _image.Store;

    internal static async Task<DirectoryImage> CreateAsync()
    {
        var (data, journal) = (new MemoryStream(), new MemoryStream());
        using (var storage = GraphStorage.Create(data, journal, new MemoryStream(), "directory")) { storage.WriteAheadJournal.Flush(); }
        return new DirectoryImage(await GraphStoreImage.OpenAsync(data.ToArray(), journal.ToArray()));
    }

    internal ValueTask<TransactionContext> BeginAsync() => Coordinator.BeginAsync(IsolationLevel.Snapshot);

    /// <summary>
    /// Opens a copy of the streams as they are now, as after a crash.
    /// </summary>
    internal async Task<DirectoryImage> CrashAsync(bool writeBack)
    {
        Storage.WriteAheadJournal.Flush();
        if (writeBack) { Storage.WriteBackDirtyPages(int.MaxValue); }
        return new DirectoryImage(await GraphStoreImage.OpenAsync(_image.Data.ToArray(), _image.Journal.ToArray()));
    }

    internal async Task ReopenAsync()
    {
        var next = await CrashAsync(writeBack: false);
        await _image.DisposeAsync();
        _image = next._image;
    }

    internal async Task PurgeAsync()
    {
        Coordinator.RunVersionPurgePass(CancellationToken.None);
        await Store.PruneIndexesAsync(Coordinator.PruneBound, CancellationToken.None);
    }

    internal int Registrations()
    {
        int count = 0;
        using var registrations = Storage.GetUnitIterator(1);
        while (registrations.MoveNext()) { count++; }
        return count;
    }

    /// <summary>
    /// Compares both trees with the records after a purge, which leaves no older version of a record.
    /// </summary>
    internal void VerifyDirectory()
    {
        var expected = new Dictionary<(byte Kind, ulong Id), ulong>();
        using (var elements = Storage.GetUnitIterator(GraphStore.ElementsOwner))
        {
            while (elements.MoveNext())
            {
                var record = elements.Current.Data.Span;
                BinaryPrimitives.ReadUInt64LittleEndian(record[8..]).ShouldBe(0UL);
                expected.Add((GraphRecordCodec.Kind(record), BinaryPrimitives.ReadUInt64LittleEndian(record[18..])),
                    GraphStorage.PackLocation(elements.Current.PageId, elements.Current.SlotIndex));
            }
        }
        ReadDirectory(Store).ShouldBe(expected, ignoreOrder: true);
    }

    /// <summary>
    /// Reads the location of every element from both trees, the changes of open transactions included.
    /// </summary>
    internal static Dictionary<(byte Kind, ulong Id), ulong> ReadDirectory(GraphStore store)
    {
        var actual = new Dictionary<(byte Kind, ulong Id), ulong>();
        foreach (byte kind in new byte[] { 1, 2 })
        {
            var index = Resolve(store, kind == 1 ? GraphLockNamespaces.Nodes : GraphLockNamespaces.Relationships);
            var cursor = index.OpenCursor(_latest, IndexKeyRange.All);
            while (cursor.MoveNextAsync().AsTask().GetAwaiter().GetResult())
            { actual.Add((kind, BinaryPrimitives.ReadUInt64BigEndian(cursor.CurrentKey.Encoded.Span)), cursor.CurrentEntryReference); }
            cursor.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        return actual;
    }

    public ValueTask DisposeAsync() => _image.DisposeAsync();

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ResolveIndex")]
    private static extern BTreeIndex Resolve(GraphStore store, ulong id);

    /// <summary>
    /// A node, or a relationship when it has a source.
    /// </summary>
    internal readonly record struct Element(ulong Source, ulong Target, int Value)
    {
        internal IReadOnlyDictionary<string, object?> Properties => new Dictionary<string, object?> { ["v"] = Value };
    }
}
