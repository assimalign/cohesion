using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Storage;

// Deviates from the repo namespace-matches-assembly rule: stateless Indexing build
// orchestration is compiled into each model; no instance crosses an assembly boundary.
namespace Assimalign.Cohesion.Database.Indexing.Internal;

/// <summary>
/// Sorts the documents and postings of one index build. They stay in memory while the statement's
/// budget admits them. The first refusal moves all of them to a temporary sort.
/// </summary>
/// <remarks>
/// A model supplies its memory budget, its temporary files and its errors.
/// </remarks>
internal abstract class PostingBuildInput : IDisposable
{
    /// <summary>
    /// The least memory of a temporary sort.
    /// </summary>
    protected const long MinimumSortMemory = 65536;

    private const long documentBytes = 48;
    private const long postingBytes = 192;
    // Sixteen bytes frame a record. A key adds its kind, a separator and the reference to the term.
    private const int maximumRecordBytes = 16 + 10 + PostingIndex.MaxTermLength + PostingIndex.MaxPayloadLength;
    private readonly CancellationToken _token;
    private List<(ulong Reference, int Length)> _documents = [];
    private List<(IndexKey Term, ulong Reference, ReadOnlyMemory<byte> Payload)> _postings = [];
    private long _reserved;
    private byte[] _key = [];
    private StorageTempStatement? _files;
    private StorageTempSorter? _sorter;
    private StorageTempSortReader? _reader;
    private bool _hasPosting;

    protected PostingBuildInput(CancellationToken token)
    {
        _token = token;
    }

    internal long Count { get; private set; }

    /// <summary>
    /// Gets the bytes that are left in the statement's budget.
    /// </summary>
    /// <param name="wanted">The bytes that the caller needs. A model may give up optional memory for them.</param>
    protected abstract long GetFreeMemory(long wanted);

    /// <summary>
    /// Reserves bytes, or throws the refusal of the statement.
    /// </summary>
    protected abstract void ReserveMemory(long bytes);

    /// <summary>
    /// Releases reserved bytes.
    /// </summary>
    protected abstract void ReleaseMemory(long bytes);

    /// <summary>
    /// Opens the temporary files of the statement. Null when the engine has no temporary space.
    /// </summary>
    protected abstract StorageTempStatement? OpenFiles();

    /// <summary>
    /// Turns a failure of the temporary files into the error of the statement.
    /// </summary>
    protected abstract Exception Translate(StorageTempException failure);

    /// <summary>
    /// Gets the part of the free memory that the temporary sort takes. It is all of it by default.
    /// </summary>
    protected virtual long GetSortMemory(long free) => free;

    /// <summary>
    /// Observes a temporary sort that has all of its input.
    /// </summary>
    protected virtual void OnSorted(StorageTempStatement files, StorageTempSorter sorter)
    {
    }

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

    /// <summary>
    /// Moves the input to a temporary sort. False when it is there already, when nothing is in memory
    /// or when the engine has no temporary space or too little memory for the sort.
    /// </summary>
    internal bool TrySpill()
    {
        if (_sorter is not null || _reserved == 0) { return false; }
        // The lists give their memory back before the sort takes its own.
        long grant = Math.Min(int.MaxValue, GetSortMemory(GetFreeMemory(0) + _reserved));
        if (grant < MinimumSortMemory || OpenFiles() is not { } files) { return false; }
        _files = files;
        Sort();
        try { _sorter = StorageTempSorter.CreateWithSortedPrefix(files, grant, maximumRecordBytes, Drain(), 64, _token); }
        catch (StorageTempException failure) { throw Translate(failure); }
        Reserve(grant);
        return true;
    }

    /// <summary>
    /// Ends the input. The postings follow the documents in one stream, so read all documents first.
    /// </summary>
    internal void Complete()
    {
        if (_sorter is null) { Sort(); return; }
        try { _reader = _sorter.Complete(_token); }
        catch (StorageTempException failure) { throw Translate(failure); }
        OnSorted(_files!, _sorter);
        _sorter.Dispose();
        Release();
        Reserve(_reader.BufferBytes);
    }

    internal IEnumerable<(ulong Reference, int Length)> Documents() => _reader is null ? _documents : ReadDocuments();

    internal IEnumerable<(IndexKey Term, ulong Reference, ReadOnlyMemory<byte> Payload)> Postings()
        => _reader is null ? _postings : ReadPostings();

    /// <summary>
    /// Reserves bytes until the input is disposed, if the statement's budget has them left.
    /// </summary>
    internal bool TryReserve(long bytes)
    {
        if (bytes > GetFreeMemory(bytes)) { return false; }
        Reserve(bytes);
        return true;
    }

    public void Dispose()
    {
        Release();
        try { _files?.Dispose(); }
        catch (AggregateException) { } // Storage counts a failed cleanup. The build has its result or its own error.
    }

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
        catch (StorageTempException failure) { throw Translate(failure); }
    }

    private static ulong Reference(ReadOnlyMemory<byte> key)
        => BinaryPrimitives.ReadUInt64BigEndian(key.Span[^sizeof(ulong)..]);

    private bool Admit(long bytes)
    {
        if (_sorter is not null || (bytes > GetFreeMemory(bytes) && TrySpill())) { return false; }
        Reserve(bytes);
        return true;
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
        catch (StorageTempException failure) { throw Translate(failure); }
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
        ReserveMemory(bytes);
        _reserved += bytes;
    }

    private void Release()
    {
        ReleaseMemory(_reserved);
        _reserved = 0;
    }
}
