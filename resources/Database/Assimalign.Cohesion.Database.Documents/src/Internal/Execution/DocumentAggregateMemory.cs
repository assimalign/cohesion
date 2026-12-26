using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;

using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

[global::System.Diagnostics.DebuggerDisplay("DocumentAggregateMemory")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DocumentAggregateMemory.DebugView))]
internal sealed class DocumentAggregateMemory
{
    private readonly long _limit;
    private readonly CancellationToken _cancellationToken;
    private long _bytes;
    private long _spare;
    private EntryList? _lists;
    private int _generation;
    private int _windowRestartVisits;

    // Fixed literal and parameter shapes belong to this statement, never to
    // the reusable syntax tree. Validation and all evaluators share them.
    internal System.Collections.Generic.Dictionary<OqlCallExpression, object>? SpatialShapes { get; set; }

    // The IN lists that no document changes, for the same reason. Null stands for a list that could
    // not be read or has no room here: the predicate walks it.
    internal System.Collections.Generic.Dictionary<OqlInExpression, DocumentInList?>? InLists { get; set; }

    internal int WindowRestartVisits { get => _windowRestartVisits; set => _windowRestartVisits = value; }

    // Without the documents that a join looked up and the lists of an index. They only save reading and may go
    // at any time, also between the two readings of a caller that releases what it has added in between.
    internal long Bytes => _bytes;
    internal long Remaining => _limit - _bytes - _spare;
    internal int Generation => _generation;

    // Drops the document that a join has not used for the longest time. False when it keeps none.
    internal Func<bool>? EvictLookup { get; set; }

    internal long PeakBytes { get; private set; }

    // Internal retained-heap probe; absent in ordinary execution.
    internal Action? RetentionObserved { get; set; }

    internal DocumentAggregateMemory(long limit, CancellationToken cancellationToken)
    {
        _limit = limit;
        _cancellationToken = cancellationToken;
    }

    internal long Retain(object? value)
    {
        long bytes = 64L + ValueBytes(value);
        Charge(bytes);
        return bytes;
    }

    // One owned representation, independent of whether it is input, scratch or output.
    internal long ValueBytes(object? value) => value switch
    {
        string text => 32L + text.Length * 2L,
        JsonElement json => 128L + JsonMarshal.GetRawUtf8Value(json).Length + 12L * Tokens(json),
        _ => 32L,
    };

    internal void Charge(long bytes)
    {
        if (!TryCharge(bytes)) { throw Exceeded(); }
    }

    internal DocumentPlanningException Exceeded()
        => new("CD05018", string.Format(CultureInfo.CurrentCulture, ErrorMessages.AggregateMemoryExceeded, _limit));

    internal bool TryCharge(long bytes)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        if (bytes > _limit - _bytes) { return false; }
        while (bytes > Remaining)
        {
            // What only saves reading makes room. A document is looked up again sooner than a list is replaced.
            if (EvictLookup?.Invoke() != true && !DropList()) { return false; }
        }
        _bytes += bytes;
        PeakBytes = Math.Max(PeakBytes, _bytes + _spare);
        RetentionObserved?.Invoke();
        return true;
    }

    internal void Release(long bytes) => _bytes -= bytes;

    // Moves charged memory to what only saves reading.
    internal void MarkSpare(long bytes) { _bytes -= bytes; _spare += bytes; }

    internal void ReleaseSpare(long bytes) => _spare -= bytes;

    private bool DropList()
    {
        var list = _lists;
        while (list is { Bytes: 0 }) { list = list.Outer; }
        list?.Drop();
        return list is not null;
    }

    internal void CountWindowRestart(OqlWindowExpression window)
    {
        if (_windowRestartVisits == 1_000_000)
        { throw new DocumentPlanningException("CD05024", ErrorMessages.WindowRestartLimitExceeded, window.Location); }
        _windowRestartVisits++;
    }

    internal void Clear()
    {
        SpatialShapes = null;
        InLists = null;
        _lists = null;
        _bytes = 0;
        _spare = 0;
        _windowRestartVisits = 0;
        _generation++;
    }

    internal void ReleaseResult(long bytes, int generation)
    { if (generation == _generation) { Release(bytes); } }

    // Lifetime owner for source rows, group keys/state, GROUP AS wrappers and DML buffers.
    // Each owner releases only its own reservations, including on refused/canceled work.
    internal Reservation Reserve() => new(this);

    [global::System.Diagnostics.DebuggerDisplay("Reservation")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(Reservation.DebugView))]
    internal sealed class Reservation : IDisposable
    {
        private readonly DocumentAggregateMemory _memory;
        private long _bytes;

        internal long Bytes => _bytes;

        internal Reservation(DocumentAggregateMemory memory) { _memory = memory; }

        internal void Charge(long bytes) { _memory.Charge(bytes); _bytes += bytes; }

        internal void Retain(object? value) => Charge(64L + _memory.ValueBytes(value));

        // Transfer a successful materialization's charge without releasing it from
        // the shared counter. The caller adopts immediately, before any further work.
        internal long Detach() { long bytes = _bytes; _bytes = 0; return bytes; }

        internal void Adopt(long bytes) => _bytes += bytes;

        internal void Rewind(long bytes)
        {
            _memory.Release(_bytes - bytes);
            _bytes = bytes;
        }

        public void Dispose()
        {
            _memory.Release(_bytes);
            _bytes = 0;
        }

        private sealed class DebugView
        {
            public DebugView(Reservation value) { _ = value; }
        }
    }

    // Keeps the documents that an index found until they are read.
    internal EntryList Keep(DocumentCatalogEntry[][] blocks) => new(this, blocks);

    // A list goes as a whole when the rows of the statement need its memory. Its reader goes on without it.
    [global::System.Diagnostics.DebuggerDisplay("EntryList")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(EntryList.DebugView))]
    internal sealed class EntryList : IDisposable
    {
        private readonly DocumentAggregateMemory _memory;
        private readonly DocumentCatalogEntry[][] _blocks;

        internal EntryList? Outer { get; }

        // The memory of the documents that are still to be read.
        internal long Bytes { get; private set; }

        internal bool IsDropped { get; private set; }

        internal EntryList(DocumentAggregateMemory memory, DocumentCatalogEntry[][] blocks)
        {
            long bytes = 0;
            foreach (var block in blocks)
            {
                foreach (var entry in block) { bytes += entry.ListedBytes; }
            }
            memory.Charge(bytes);
            memory.MarkSpare(bytes);
            _memory = memory;
            _blocks = blocks;
            Bytes = bytes;
            Outer = memory._lists;
            memory._lists = this;
        }

        internal void Release(long bytes) { _memory.ReleaseSpare(bytes); Bytes -= bytes; }

        internal void Drop()
        {
            Array.Clear(_blocks);
            Release(Bytes);
            IsDropped = true;
        }

        public void Dispose()
        {
            Release(Bytes);
            while (_memory._lists is { Bytes: 0 } list) { _memory._lists = list.Outer; }
        }

        private sealed class DebugView
        {
            public DebugView(EntryList value) { _ = value; }
        }
    }

    private long Tokens(JsonElement json)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        long count = 1;
        if (json.ValueKind == JsonValueKind.Array)
        {
            count++;
            foreach (var item in json.EnumerateArray()) { count += Tokens(item); }
        }
        else if (json.ValueKind == JsonValueKind.Object)
        {
            count++;
            foreach (var property in json.EnumerateObject()) { count += 1 + Tokens(property.Value); }
        }
        return count;
    }

    private sealed class DebugView
    {
        public DebugView(DocumentAggregateMemory value) { _ = value; }
    }
}
