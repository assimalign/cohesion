using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Threading;

using Assimalign.Cohesion.Database.Storage.Internal;

namespace Assimalign.Cohesion.Database.Storage;

/// <summary>
/// Reads a sealed run or a captured prefix with one private page and caller-owned record memory.
/// </summary>
[DebuggerDisplay("StorageTempRunReader")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed class StorageTempRunReader : IDisposable
{
    private readonly StorageTempRun _run;
    private Memory<byte> _page;
    private long _pageIndex;
    private long _records;
    private int _position;
    private int _used;
    private bool _disposed;
    private bool _failed;
    private int _seekOffset;
    private bool _seeked;
    private bool _checkBoundary;
    internal bool ConsumePages { get; init; }
    internal long RecordsRead => _records;
    private readonly long _prefixLength = -1;
    private readonly long _prefixCount;
    private readonly long _prefixStride;
    private readonly int _prefixMaximum;
    private long _nextPosition;
    internal StorageTempRunReader(StorageTempRun run, Memory<byte> page) { _run = run; _page = page; }
    internal StorageTempRunReader(StorageTempRun run, Memory<byte> page, bool prefix) : this(run, page)
    {
        if (prefix)
        {
            _prefixLength = run.Position; _prefixCount = run.RecordCount;
            _prefixStride = run.FixedRecordStride; _prefixMaximum = run.MaximumRecordLength;
        }
    }
    internal StorageTempRunReader(StorageTempRun run, Memory<byte> page, long position)
    {
        _run = run;
        _page = page;
        PositionAt(position);
    }

    /// <summary>
    /// Repositions the reader at a boundary saved from this run's <see cref="StorageTempRun.Position"/>.
    /// </summary>
    /// <param name="position">A saved record boundary or the end of this run.</param>
    /// <exception cref="ArgumentOutOfRangeException">The position is outside the run.</exception>
    /// <exception cref="ObjectDisposedException">The reader, its run or its statement is disposed.</exception>
    /// <exception cref="StorageTempException">A prior read permanently failed.</exception>
    /// <remarks>The next read checks the destination page and its record boundaries.
    /// A position inside a record or its length prefix makes that read throw
    /// <see cref="StorageTempException"/> with code CK05004 and permanently fails the reader.</remarks>
    public void Seek(long position)
    {
        lock (_run.Sync)
        {
            CheckSeek();
            ArgumentOutOfRangeException.ThrowIfNegative(position);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(position, _prefixLength >= 0 ? _prefixLength : _run.Position);
            PositionAt(position);
        }
    }

    /// <summary>
    /// Repositions the reader by ordinal in a run of equally sized records.
    /// </summary>
    /// <param name="ordinal">The zero-based record number, or the count for end of run.</param>
    /// <exception cref="ArgumentOutOfRangeException">The ordinal is outside the run.</exception>
    /// <exception cref="InvalidOperationException">The run contains differently sized records.</exception>
    /// <exception cref="ObjectDisposedException">The reader, its run or its statement is disposed.</exception>
    /// <exception cref="StorageTempException">A prior read permanently failed.</exception>
    public void SeekFixedRecord(long ordinal)
    {
        lock (_run.Sync)
        {
            CheckSeek();
            ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(ordinal, _prefixLength >= 0 ? _prefixCount : _run.RecordCount);
            long stride = _prefixLength >= 0 ? _prefixStride : _run.FixedRecordStride;
            if (stride == 0)
            {
                throw new InvalidOperationException(ErrorMessages.TempVariableRecordSizes);
            }
            PositionAt(ordinal * stride, checkBoundary: false);
        }
    }

    private void CheckSeek()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_failed) { throw new StorageTempException(StorageTempException.DamageCode, ErrorMessages.TempReaderFailed); }
        _run.Check();
    }

    private void PositionAt(long position, bool checkBoundary = true)
    {
        _nextPosition = position;
        _seeked = true;
        _records = 0;
        _seekOffset = 0;
        _checkBoundary = checkBoundary;
        long page = position / StorageTempRun.PayloadSize;
        int offset = (int)(position % StorageTempRun.PayloadSize);
        if (position == _run.Position)
        {
            _records = _run.RecordCount;
            _pageIndex = _run.PageCount;
        }
        else
        {
            // Validate the destination again on read, including a seek within the
            // previous page. A disk error since the prior read must still surface.
            _pageIndex = page;
            _seekOffset = offset;
        }
        _used = 0;
        _position = 0;
    }

    /// <summary>Copies the next record into a caller-owned destination.</summary>
    /// <param name="destination">At least the run's MaximumRecordLength bytes.</param>
    /// <param name="length">The copied length; zero at end or on failure.</param>
    /// <param name="cancellationToken">Checked before each page and record.</param>
    /// <returns>True for a record, including an empty record; false at end.</returns>
    /// <exception cref="ArgumentException">The destination cannot fit the run's largest record.</exception>
    /// <exception cref="StorageTempException">Integrity failed, a previous read failed (CK05004), or temporary I/O failed (CK05005).</exception>
    /// <exception cref="ObjectDisposedException">The reader is disposed, or the run or statement is disposed on the first failed read; retries raise CK05004.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested; subsequent reads fail with CK05004.</exception>
    /// <remarks>Every failure after argument validation permanently fails this reader, including
    /// cancellation before any record bytes were consumed. Argument refusals leave it usable.</remarks>
    public bool TryRead(Span<byte> destination, out int length, CancellationToken cancellationToken = default)
    {
        lock (_run.Sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            int maximum = _prefixLength >= 0 ? _prefixMaximum : _run.MaximumRecordLength;
            if (destination.Length < maximum) { throw new ArgumentException(ErrorMessages.TempDestinationSmall, nameof(destination)); }
            length = 0;
            if (_failed) { throw new StorageTempException(StorageTempException.DamageCode, ErrorMessages.TempReaderFailed); }
            try
            {
                _run.Check(); cancellationToken.ThrowIfCancellationRequested();
                if (_records == 0) { _run.ValidateLength(); }
                if (_prefixLength >= 0 && _nextPosition == _prefixLength) { _run.ValidateLength(); return false; }
                if (_prefixLength < 0 && (!_seeked && _records == _run.RecordCount || _seeked && _pageIndex == _run.PageCount && _position == _used))
                {
                    _run.ValidateLength();
                    if (_position != _used || _pageIndex != _run.PageCount) { throw StorageTempException.Damage(); }
                    return false;
                }
                Span<byte> header = stackalloc byte[4];
                Read(header, cancellationToken);
                int size = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (size < 0 || size > maximum || _prefixLength >= 0 && size > _prefixLength - _nextPosition - sizeof(int))
                { throw StorageTempException.Damage(); }
                // Reassemble straight into the caller's one charged destination.
                // Only publish the length once every fragment has passed page validation.
                var record = destination[..size];
                while (record.Length > StorageTempRun.FragmentSize)
                {
                    Read(record[..StorageTempRun.FragmentSize], cancellationToken);
                    record = record[StorageTempRun.FragmentSize..];
                }
                Read(record, cancellationToken);
                if (_prefixLength >= 0) { _nextPosition += sizeof(int) + (long)size; }
                _records++;
                length = size; return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { _failed = true; throw StorageTempException.Unavailable(error); }
            catch { _failed = true; throw; }
        }
    }
    private void Read(Span<byte> destination, CancellationToken token)
    {
        while (!destination.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            if (_position == _used)
            {
                if (_pageIndex >= _run.PageCount) { throw StorageTempException.Damage(); }
                if (ConsumePages) { _run.ReadMergePage(_pageIndex, _page.Span, token); }
                else { _run.ReadPage(_pageIndex, _page.Span); }
                token.ThrowIfCancellationRequested();
                var page = _page.Span;
                int used = BinaryPrimitives.ReadUInt16LittleEndian(page[16..]);
                int firstRecord = BinaryPrimitives.ReadUInt16LittleEndian(page[18..]);
                uint crc = BinaryPrimitives.ReadUInt32LittleEndian(page[28..]);
                BinaryPrimitives.WriteUInt32LittleEndian(page[28..], 0);
                if (BinaryPrimitives.ReadInt32LittleEndian(page) != StorageTempRun.Magic ||
                    BinaryPrimitives.ReadInt32LittleEndian(page[4..]) != StorageTempRun.FormatVersion ||
                    BinaryPrimitives.ReadInt64LittleEndian(page[8..]) != _pageIndex ||
                    BinaryPrimitives.ReadUInt64LittleEndian(page[20..]) != _run.RunId ||
                    used <= 0 || used > StorageTempRun.PayloadSize ||
                    (firstRecord != ushort.MaxValue && firstRecord >= used) || (_pageIndex == 0 && firstRecord != 0) ||
                    (_pageIndex + 1 < _run.PageCount && used != StorageTempRun.PayloadSize) || crc != Crc32C.Compute(page))
                { throw StorageTempException.Damage(); }
                if (_checkBoundary)
                {
                    CheckBoundary(page.Slice(StorageTempRun.HeaderSize, used), firstRecord, _seekOffset);
                    _checkBoundary = false;
                }
                _used = used; _position = _seekOffset; _seekOffset = 0; _pageIndex++;
                if (_position >= _used) { throw StorageTempException.Damage(); }
            }
            int take = Math.Min(destination.Length, _used - _position);
            _page.Span.Slice(StorageTempRun.HeaderSize + _position, take).CopyTo(destination);
            _position += take; destination = destination[take..];
        }
    }

    private void CheckBoundary(ReadOnlySpan<byte> payload, int first, int offset)
    {
        // Bytes before the first header are a continuation from an earlier page.
        if (first > offset) { throw StorageTempException.Damage(); }
        long stride = _run.FixedRecordStride;
        if (stride != 0)
        {
            if ((offset - first) % stride != 0) { throw StorageTempException.Damage(); }
            return;
        }
        while (first < offset)
        {
            if (offset - first < sizeof(int)) { throw StorageTempException.Damage(); }
            int length = BinaryPrimitives.ReadInt32LittleEndian(payload[first..]);
            if (length < 0 || length > _run.MaximumRecordLength || length > offset - first - sizeof(int))
            { throw StorageTempException.Damage(); }
            first += sizeof(int) + length;
        }
    }
    /// <summary>Releases the private page; the run remains available to other readers.</summary>
    public void Dispose() { lock (_run.Sync) { _disposed = true; _page = Memory<byte>.Empty; } }
    private sealed class DebugView { public DebugView(StorageTempRunReader target) { } }
}
