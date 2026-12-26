using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// Sorts the documents and postings of one index build. They stay in memory while the
// statement's budget admits them. The first refusal moves all of them to a temporary sort.
[DebuggerDisplay("SQL posting build input")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlPostingBuildInput : IDisposable
{
    private const long documentBytes = 48;
    private const long postingBytes = 192;
    // Sixteen bytes frame a record. A key adds its kind, a separator and the reference to the term.
    private const int maximumRecordBytes = 16 + 10 + PostingIndex.MaxTermLength + PostingIndex.MaxPayloadLength;
    private readonly SqlStatementMetrics _metrics;
    private readonly SqlDatabaseEngine? _engine;
    private readonly CancellationToken _token;
    private readonly long _budget;
    private List<(ulong Reference, int Length)> _documents = [];
    private List<(IndexKey Term, ulong Reference, ReadOnlyMemory<byte> Payload)> _postings = [];
    private long _reserved;
    private byte[] _key = [];
    private StorageTempStatement? _statement;
    private StorageTempSorter? _sorter;
    private StorageTempSortReader? _reader;
    private bool _hasPosting;

    internal SqlPostingBuildInput(SqlStatementMetrics metrics, long budget, SqlDatabaseEngine? engine, CancellationToken token)
    {
        _metrics = metrics;
        _budget = budget;
        _engine = engine;
        _token = token;
    }

    internal long Count { get; private set; }

    internal void AddDocument(ulong reference, int length)
    {
        Count++;
        if (Admit(documentBytes)) { _documents.Add((reference, length)); }
        else { AppendDocument(reference, length); }
    }

    internal void AddPosting(PostingTerm term, ulong reference)
    {
        if (Admit(postingBytes + term.Term.Length + term.Payload.Length))
        { _postings.Add((term.Term, reference, term.Payload)); }
        else { AppendPosting(term.Term, reference, term.Payload.Span); }
    }

    // Ends the input. The postings follow the documents in one stream, so read all documents first.
    internal void Complete()
    {
        if (_sorter is null) { Sort(); return; }
        try { _reader = _sorter.Complete(_token); }
        catch (StorageTempException failure) { throw SqlSpilledResultSet.Translate(failure); }
        SqlSortSpillMetrics.Record(_metrics, _statement!, _sorter);
        _sorter.Dispose();
        Release();
        Reserve(_reader.BufferBytes);
    }

    internal IEnumerable<(ulong Reference, int Length)> Documents() => _reader is null ? _documents : ReadDocuments();

    internal IEnumerable<(IndexKey Term, ulong Reference, ReadOnlyMemory<byte> Payload)> Postings()
        => _reader is null ? _postings : ReadPostings();

    private IEnumerable<(ulong Reference, int Length)> ReadDocuments()
    {
        while (MoveNext())
        {
            if (_reader!.Key.Span[0] != 0) { _hasPosting = true; yield break; }
            yield return (Reference(_reader.Key), BinaryPrimitives.ReadInt32LittleEndian(_reader.Value.Span));
        }
    }

    private IEnumerable<(IndexKey Term, ulong Reference, ReadOnlyMemory<byte> Payload)> ReadPostings()
    {
        for (; _hasPosting; _hasPosting = MoveNext())
        {
            var key = _reader!.Key;
            yield return (new IndexKey(key[1..^(sizeof(ulong) + 1)]), Reference(key), _reader.Value);
        }
    }

    private bool MoveNext()
    {
        try { return _reader!.MoveNext(_token); }
        catch (StorageTempException failure) { throw SqlSpilledResultSet.Translate(failure); }
    }

    private static ulong Reference(ReadOnlyMemory<byte> key)
        => BinaryPrimitives.ReadUInt64BigEndian(key.Span[^sizeof(ulong)..]);

    private bool Admit(long bytes)
    {
        if (_sorter is not null) { return false; }
        try { Reserve(bytes); return true; }
        catch (SqlExecutionException failure) when (failure.Diagnostics[0].Code == SqlExecutionException.StatementMemoryBudgetCode)
        {
            // The sort takes all memory of the statement that the lists leave when they are gone.
            long grant = Math.Min(int.MaxValue, _budget - (_metrics.HashMemoryBytes - _reserved));
            if (grant < 65536 || _engine is not { TempSpace: { } space }) { throw; }
            Spill(space, _engine.StatementTempSpaceQuota, grant);
            return false;
        }
    }

    private void Spill(StorageTempSpace space, long quota, long grant)
    {
        Sort();
        try
        {
            _statement = space.CreateStatement(quota);
            _sorter = StorageTempSorter.CreateWithSortedPrefix(_statement, grant, maximumRecordBytes, Drain(), 64, _token);
        }
        catch (StorageTempException failure) { throw SqlSpilledResultSet.Translate(failure); }
        Reserve(grant);
    }

    private IEnumerable<(ReadOnlyMemory<byte> Key, ReadOnlyMemory<byte> Value)> Drain()
    {
        var value = new byte[sizeof(int)];
        foreach (var (reference, length) in _documents)
        {
            BinaryPrimitives.WriteInt32LittleEndian(value, length);
            yield return (DocumentKey(reference), value);
        }
        foreach (var (term, reference, payload) in _postings) { yield return (PostingKey(term, reference), payload); }
        _documents = [];
        _postings = [];
        Release();
    }

    private void Sort()
    {
        _documents.Sort(static (left, right) => left.Reference.CompareTo(right.Reference));
        _postings.Sort(static (left, right) =>
        {
            int order = left.Term.CompareTo(right.Term);
            return order == 0 ? left.Reference.CompareTo(right.Reference) : order;
        });
    }

    private void AppendDocument(ulong reference, int length)
    {
        Span<byte> value = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(value, length);
        Append(DocumentKey(reference), value);
    }

    private void AppendPosting(IndexKey term, ulong reference, ReadOnlySpan<byte> payload)
        => Append(PostingKey(term, reference), payload);

    private void Append(ReadOnlyMemory<byte> key, ReadOnlySpan<byte> value)
    {
        try { _sorter!.Append(key.Span, value, _token); }
        catch (StorageTempException failure) { throw SqlSpilledResultSet.Translate(failure); }
    }

    private ReadOnlyMemory<byte> DocumentKey(ulong reference) => Key(0, default, reference);

    // The zero ends the term, so that a term sorts before the longer terms that start with it.
    // No text term has a zero byte, and all cells of a spatial index have the same length.
    private ReadOnlyMemory<byte> PostingKey(IndexKey term, ulong reference) => Key(1, term.Encoded.Span, reference);

    private ReadOnlyMemory<byte> Key(byte kind, ReadOnlySpan<byte> term, ulong reference)
    {
        int length = term.Length + sizeof(ulong) + 2;
        if (_key.Length < length) { _key = new byte[length]; }
        _key[0] = kind;
        term.CopyTo(_key.AsSpan(1));
        _key[length - sizeof(ulong) - 1] = 0;
        BinaryPrimitives.WriteUInt64BigEndian(_key.AsSpan(length - sizeof(ulong)), reference);
        return _key.AsMemory(0, length);
    }

    private void Reserve(long bytes)
    {
        _metrics.ReserveHashMemory(bytes, _budget);
        _reserved += bytes;
    }

    private void Release()
    {
        _metrics.ReleaseHashMemory(_reserved);
        _reserved = 0;
    }

    public void Dispose()
    {
        Release();
        try { _statement?.Dispose(); }
        catch (AggregateException) { } // Storage counts a failed cleanup. The build has its result or its own error.
    }

    private sealed class DebugView
    {
        public DebugView(SqlPostingBuildInput target)
        {
            _ = target;
        }
    }
}
