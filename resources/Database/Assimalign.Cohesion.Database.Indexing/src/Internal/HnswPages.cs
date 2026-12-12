using System;
using System.Buffers.Binary;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

// The metadata root identifies both the physical structure and its rollback latch.
// All instance operations run under that latch. No cached header, slot count or
// reference mapping can survive restoration of its page pre-image.
[DebuggerDisplay("HnswPages")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed partial class HnswPages
{
    internal const int Version = 1;
    internal const int MaximumLevel = 31;
    private const int bodyBytes = Page.Size - Page.HeaderSize;
    private const int elementHeaderSize = 4;
    private const int olderOffset = 32;
    private const int inlineBaseOffset = 40;
    private const ulong tombstoneMask = 1UL << 63;
    private readonly Storage.Storage _storage;
    private readonly BTreeIndex _dictionary;
    private readonly bool _externalBase;
    private readonly int _coordinatesOffset;
    private readonly int _recordBytes;
    private readonly int _slots;

    internal HnswPages(BTreeIndexManagerOptions options, HnswIndexRegistration registration, Definition definition)
    {
        _storage = options.Storage;
        Registration = registration;
        Dimension = definition.Dimension;
        Metric = definition.Metric;
        M = definition.M;
        EfConstruction = definition.Ef;
        Latch = BTreeLatches.Get(_storage, registration.RootPageId);
        _dictionary = new BTreeIndex(_storage, options.TransactionSource, null, registration.OwnerId,
            new IndexDefinition(registration.Name), definition.Dictionary, structureLatch: Latch);
        int baseBytes = 2 * M * sizeof(uint);
        _externalBase = elementHeaderSize + inlineBaseOffset + baseBytes + sizeof(float) * Dimension > bodyBytes;
        _coordinatesOffset = inlineBaseOffset + (_externalBase ? 0 : baseBytes);
        _recordBytes = _coordinatesOffset + sizeof(float) * Dimension;
        _slots = (bodyBytes - elementHeaderSize) / _recordBytes;
    }

    internal HnswIndexRegistration Registration { get; }
    internal StoragePageLatch Latch { get; }
    internal int Dimension { get; }
    internal VectorMetric Metric { get; }
    internal int M { get; }
    internal int EfConstruction { get; }

    internal static HnswPages Create(BTreeIndexManagerOptions options, StorageTransaction bracket,
        ulong owner, string name, int dimension, VectorMetric metric, int m, int efConstruction)
    {
        var storage = options.Storage;
        long root;
        using (var page = storage.AllocatePageForWrite(bracket, PageType.Index, owner)) { root = (long)page.Id; }
        var latch = BTreeLatches.Get(storage, root);
        latch.EnterWrite();
        try
        {
            using var dictionary = storage.AllocatePageForWrite(bracket, PageType.Index, latch, owner);
            BTreeNode.Initialize(dictionary.Page.AsBodySpan(), BTreeNode.LeafKind);
            dictionary.MarkDirty();
            using var metadata = storage.OpenPageForWrite(bracket, (PageId)root, latch);
            var body = metadata.Page.AsBodySpan();
            body.Clear();
            "HNSW"u8.CopyTo(body);
            body[4] = Version;
            body[5] = (byte)metric;
            body[6] = (byte)m;
            BinaryPrimitives.WriteUInt16LittleEndian(body[8..], (ushort)dimension);
            BinaryPrimitives.WriteUInt16LittleEndian(body[10..], (ushort)efConstruction);
            BinaryPrimitives.WriteInt64LittleEndian(body[16..], (long)dictionary.Id);
            metadata.MarkDirty();
            return new HnswPages(options, new HnswIndexRegistration(owner, name, root),
                new Definition(dimension, metric, m, efConstruction, (long)dictionary.Id));
        }
        finally { latch.ExitWrite(); }
    }

    internal static Definition ReadDefinition(Storage.Storage storage, HnswIndexRegistration registration)
    {
        var latch = BTreeLatches.Get(storage, registration.RootPageId);
        latch.EnterRead();
        try
        {
            int version = 0;
            if (registration.OwnerId != 0 && IsAllocated(storage, registration.RootPageId))
            {
                using var pin = storage.PageManager.GetPage((PageId)registration.RootPageId);
                var body = pin.Page.AsBodySpan();
                if (IsOwnedBy(pin, registration.OwnerId) && body.Length == bodyBytes && body[..4].SequenceEqual("HNSW"u8))
                {
                    version = body[4];
                    if (version == Version)
                    {
                        var definition = DecodeDefinition(body);
                        if (definition.IsValid() && IsHeadValid(body) && (ReadUInt32(body, 24) == 0) == (ReadUInt32(body, 28) == 0) &&
                            definition.Dictionary != registration.RootPageId && IsAllocated(storage, definition.Dictionary))
                        {
                            using var dictionary = storage.PageManager.GetPage((PageId)definition.Dictionary);
                            if (IsOwnedBy(dictionary, registration.OwnerId) && BTreeNode.IsCurrentFormat(dictionary.Page.AsBodySpan()))
                            { return definition; }
                        }
                        version = 0;
                    }
                }
            }
            IndexEventSource.Log.IndexFormatRefused(storage, new BTreeIndexRegistration(registration.OwnerId,
                new IndexDefinition(registration.Name, IndexKind.Hnsw), registration.RootPageId), version);
            throw new IndexFormatException(registration.Name, registration.OwnerId, registration.RootPageId, version,
                Version, ErrorMessages.HnswFormatRefused);
        }
        finally { latch.ExitRead(); }
    }

    private static Definition DecodeDefinition(ReadOnlySpan<byte> body)
        => new(BinaryPrimitives.ReadUInt16LittleEndian(body[8..]), (VectorMetric)body[5], body[6],
            BinaryPrimitives.ReadUInt16LittleEndian(body[10..]), BinaryPrimitives.ReadInt64LittleEndian(body[16..]));

    internal readonly record struct Definition(int Dimension, VectorMetric Metric, int M, int Ef, long Dictionary)
    {
        internal bool IsValid() => Dimension is >= 1 and <= 2000 && Metric is >= VectorMetric.L2 and <= VectorMetric.L1 &&
            M is >= 4 and <= 16 && Ef >= M && Ef <= 1024 && Dictionary > 0;
    }

    private static bool IsHeadValid(ReadOnlySpan<byte> body)
    {
        long side = BinaryPrimitives.ReadInt64LittleEndian(body[32..]);
        return side >= 0 && side <= long.MaxValue >> 10 && body[7] <= MaximumLevel &&
            (ReadUInt32(body, 24) == 0 ? body[7] == 0 : ReadUInt32(body, 28) != 0);
    }

    private static bool IsOwnedBy(StoragePageHandle handle, ulong owner)
        => handle.Page.Type == PageType.Index && handle.Page.OwnerId == owner && !handle.Page.IsOverflow;

    private IndexCorruptionException ReportCorruption(long page, int version = 0)
    {
        IndexEventSource.Log.IndexCorruptionDetected(_storage, Registration.Name, page, version);
        return new IndexCorruptionException(Registration.Name, page, version, Version, ErrorMessages.HnswPageDamaged);
    }

    private Span<byte> GetMetadataBody(StoragePageHandle pin)
    {
        var body = pin.Page.AsBodySpan();
        if (!IsOwnedBy(pin, Registration.OwnerId) || body.Length != bodyBytes || !body[..4].SequenceEqual("HNSW"u8))
        { throw ReportCorruption((long)pin.Id); }
        if (body[4] != Version || !IsHeadValid(body) ||
            DecodeDefinition(body) != new Definition(Dimension, Metric, M, EfConstruction, _dictionary.RootPageId))
        { throw ReportCorruption((long)pin.Id, body[4]); }
        return body;
    }

    internal (long Entry, int Top) ReadHead()
    {
        using var pin = Read(Registration.RootPageId);
        var body = GetMetadataBody(pin);
        return (ReadUInt32(body, 24), body[7]);
    }

    internal long ReadTail()
    {
        using var pin = Read(Registration.RootPageId);
        return ReadUInt32(GetMetadataBody(pin), 28);
    }

    internal void Claim(StorageTransaction bracket)
    {
        using var pin = Write(bracket, Registration.RootPageId);
        GetMetadataBody(pin);
    }

    internal void SetEntry(StorageTransaction bracket, long page, int top)
    {
        using var pin = Write(bracket, Registration.RootPageId);
        var body = GetMetadataBody(pin);
        WriteAddress(body, 24, page);
        body[7] = checked((byte)top);
        pin.MarkDirty();
    }

    internal long ReadLatest(ulong reference)
    {
        var value = _dictionary.ReadDictionaryValue(IndexKey.FromUInt64(reference));
        if (value.Data is null) { return 0; }
        if (value.Data.Length != sizeof(uint)) { throw ReportCorruption(value.PageId); }
        long id = ReadUInt32(value.Data, 0);
        if (id != 0)
        {
            using var pin = Read(GetPageId(id));
            if (ReadUInt64(GetRecord(pin, id), 0) != reference) { throw ReportCorruption(value.PageId); }
        }
        return id;
    }

    internal void SetLatest(StorageTransaction bracket, ulong reference, long id)
    {
        var key = IndexKey.FromUInt64(reference);
        var previous = _dictionary.ReadDictionaryValue(key, bracket);
        var value = new byte[sizeof(uint)];
        WriteAddress(value, 0, id);
        _dictionary.WriteDictionaryValue(bracket, key, previous, value);
    }

    private static bool IsAllocated(Storage.Storage storage, long page)
        => page > 0 && storage.FreeSpaceMap.IsAllocated((PageId)page);

    private StoragePageHandle Read(long page)
    {
        try { return _storage.PageManager.GetPage((PageId)page); }
        catch (StorageIOException) when (!IsAllocated(_storage, page)) { throw ReportCorruption(page); }
    }

    private StoragePageHandle Write(StorageTransaction bracket, long page)
    {
        try { return _storage.OpenPageForWrite(bracket, (PageId)page, Latch); }
        catch (StorageIOException) when (!IsAllocated(_storage, page)) { throw ReportCorruption(page); }
    }

    private StoragePageHandle AllocatePage(StorageTransaction bracket)
        => _storage.AllocatePageForWrite(bracket, PageType.Index, Latch, Registration.OwnerId);

    private static uint ReadUInt32(ReadOnlySpan<byte> bytes, int offset)
        => BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);
    private static ulong ReadUInt64(ReadOnlySpan<byte> bytes, int offset)
        => BinaryPrimitives.ReadUInt64LittleEndian(bytes[offset..]);
    private static void WriteAddress(Span<byte> bytes, int offset, long id)
        => BinaryPrimitives.WriteUInt32LittleEndian(bytes[offset..], checked((uint)id));
    private static void WriteUInt64(Span<byte> bytes, int offset, ulong value)
        => BinaryPrimitives.WriteUInt64LittleEndian(bytes[offset..], value);

    private sealed class DebugView
    {
        public DebugView(HnswPages value) { _ = value; }
    }
}
