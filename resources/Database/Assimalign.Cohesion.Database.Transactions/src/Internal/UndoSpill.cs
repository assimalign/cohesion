using System;
using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Transactions.Internal;

// The oldest chunks of one undo ledger, in temporary files. Every write makes one new file of
// whole chunks and seals it, because a failed append loses the file it wrote to: the caller
// keeps its chunks until Write returns, so no failure can lose undo. Reads keep the two chunks
// a record can touch while the ledger walks in either direction. Only one thread uses a ledger.
[DebuggerDisplay("UndoSpill")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class UndoSpill : IDisposable
{
    private const int none = -1;
    private readonly UndoLedgerBudget _budget;
    private readonly StorageTempStatement _files;
    private readonly List<(StorageTempRun Run, int First, int Count)> _segments = new(1);
    private (int Index, byte[]? Bytes) _newest = (none, null);
    private (int Index, byte[]? Bytes) _older = (none, null);
    private StorageTempRunReader? _reader;
    private int _readerSegment = none;

    internal UndoSpill(UndoLedgerBudget budget)
    {
        _budget = budget;
        _files = budget.Space!.CreateStatement(long.MaxValue);
    }

    internal int ChunkCount { get; private set; }

    // Physical bytes, with page framing and with chunks a truncation cut off inside a file.
    internal long Bytes => _files.PhysicalBytes;

    internal void Write(List<byte[]> chunks, int count)
    {
        var run = _files.CreateRun();
        try
        {
            for (int i = 0; i < count; i++)
            {
                _budget.BeforeSpillWrite?.Invoke();
                run.Append(chunks[i].AsSpan(0, UndoLedger.ChunkSize));
            }
            run.Seal();
            _segments.Add((run, ChunkCount, count));
        }
        catch
        {
            Close(run);
            throw;
        }
        ChunkCount += count;
    }

    // The bytes stay valid until the second next call for another chunk.
    internal byte[] Read(int index)
    {
        if (_newest.Index != index)
        {
            (_newest, _older) = (_older, _newest);
            if (_newest.Index != index) { Load(index); }
        }
        return _newest.Bytes!;
    }

    // Moves the last chunk back to its owner, which continues to write in it.
    internal void TakeLast(Span<byte> target)
    {
        Read(ChunkCount - 1).AsSpan(0, UndoLedger.ChunkSize).CopyTo(target);
        Truncate(ChunkCount - 1);
    }

    // Closes every file past the end. A file the end falls into keeps its size until it closes.
    internal void Truncate(int chunks)
    {
        if (chunks >= ChunkCount) { return; }
        while (_segments.Count != 0 && _segments[^1].First >= chunks)
        {
            if (_readerSegment == _segments.Count - 1) { CloseReader(); }
            var run = _segments[^1].Run;
            _segments.RemoveAt(_segments.Count - 1);
            Close(run);
        }
        if (_segments.Count != 0) { _segments[^1] = _segments[^1] with { Count = chunks - _segments[^1].First }; }
        // The next write can give a removed index other bytes.
        if (_newest.Index >= chunks) { _newest.Index = none; }
        if (_older.Index >= chunks) { _older.Index = none; }
        ChunkCount = chunks;
    }

    public void Dispose()
    {
        CloseReader();
        Return(ref _newest);
        Return(ref _older);
        _segments.Clear();
        ChunkCount = 0;
        try { _files.Dispose(); }
        catch (AggregateException) { } // Storage reported each failed close and released its bytes. The undo is over.
    }

    private void Load(int index)
    {
        _newest.Index = none;
        _newest.Bytes ??= _budget.Pool.Rent(UndoLedger.ChunkSize);
        int segment = _readerSegment != none && Holds(_readerSegment, index) ? _readerSegment : Find(index);
        try
        {
            _budget.BeforeSpillRead?.Invoke();
            if (_readerSegment != segment)
            {
                CloseReader();
                _reader = _segments[segment].Run.OpenReader(StorageTempSpace.PageSize);
                _readerSegment = segment;
            }
            _reader!.SeekFixedRecord(index - _segments[segment].First);
            _reader.TryRead(_newest.Bytes, out _);
        }
        catch
        {
            // A reader refuses every read after a failed one. A retry opens another.
            CloseReader();
            throw;
        }
        _newest.Index = index;
    }

    private bool Holds(int segment, int index)
        => index >= _segments[segment].First && index - _segments[segment].First < _segments[segment].Count;

    private int Find(int index)
    {
        int low = 0, high = _segments.Count - 1;
        while (low < high)
        {
            int middle = (low + high + 1) / 2;
            if (_segments[middle].First <= index) { low = middle; }
            else { high = middle - 1; }
        }
        return low;
    }

    private void CloseReader()
    {
        _reader?.Dispose();
        _reader = null;
        _readerSegment = none;
    }

    private void Return(ref (int Index, byte[]? Bytes) cached)
    {
        if (cached.Bytes is { } bytes) { _budget.Pool.Return(bytes, clearArray: true); }
        cached = (none, null);
    }

    private static void Close(StorageTempRun run)
    {
        try { run.Dispose(); }
        catch (StorageTempException) { } // Storage reported it and released the bytes. Nobody reads the file again.
    }

    private sealed class DebugView
    {
        public DebugView(UndoSpill value) { _ = value; }
    }
}
