using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

using Microsoft.Win32.SafeHandles;

using Assimalign.Cohesion.Database.Storage.Internal;

namespace Assimalign.Cohesion.Database.Storage;

/// <summary>
/// Stores append-only byte records with independent readers over sealed runs or captured prefixes.
/// </summary>
[DebuggerDisplay("StorageTempRun {RecordCount}")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed class StorageTempRun : IDisposable
{
    internal const int HeaderSize = 32;
    internal const int PayloadSize = StorageTempSpace.PageSize - HeaderSize;
    // One length frames the whole chain. Full fragments have an implicit successor
    // until the declared byte count is consumed. No padding, per-fragment length
    // or extra page at an exact multiple, so positions and fixed strides are unchanged.
    internal const int FragmentSize = 16 * 1024;
    internal const int Magic = 0x31504D54;
    private readonly StorageTempStatement _statement;
    private readonly FileStream _file;
    private readonly SafeFileHandle _handle;
    internal readonly object Sync = new();
    internal readonly ulong RunId;
    internal const int FormatVersion = 3;
    private Memory<byte> _page;
    private int _used;
    private ushort _firstRecordOffset = ushort.MaxValue;
    private long _pages;
    private long _writtenPages;
    private bool _sealed;
    private bool _disposed;
    internal StorageTempSpace Space => _statement.Space;
    internal long PageCount => _pages;
    // A sorter can omit its 16-byte frame on an initial sequence of bare keys.
    // Keep merge scheduling independent of that physical representation.
    internal long BareKeys { get; set; }
    internal long SortPages => (_length + 16 * BareKeys + PayloadSize - 1) / PayloadSize;
    // The average framed width equals the maximum only when every record has that width.
    internal long FixedRecordStride
    {
        get
        {
            long stride = sizeof(int) + (long)MaximumRecordLength;
            return RecordCount == 0 || _length / RecordCount == stride ? stride : 0;
        }
    }

    internal StorageTempRun(StorageTempStatement statement, FileStream file)
    {
        _statement = statement; _file = file; _handle = file.SafeFileHandle;
        Span<byte> identity = stackalloc byte[8]; RandomNumberGenerator.Fill(identity);
        RunId = BinaryPrimitives.ReadUInt64LittleEndian(identity);
    }
    /// <summary>Gets the number of appended records.</summary>
    public long RecordCount { get; private set; }
    /// <summary>Gets the largest record length, for sizing a caller-owned read destination.</summary>
    public int MaximumRecordLength { get; private set; }
    /// <summary>Gets whether appending has finished.</summary>
    public bool IsSealed => _sealed;

    /// <summary>Gets an opaque position for the next appended record.</summary>
    /// <remarks>Save this value immediately before Append. A sealed run can open a reader
    /// at a saved position, including a record crossing a page boundary. Positions belong
    /// to this run only; callers must not perform arithmetic on them.</remarks>
    /// <exception cref="ObjectDisposedException">The run or its statement is disposed.</exception>
    public long Position { get { lock (Sync) { Check(); return _length; } } }
    private long _length;

    /// <summary>Copies one record, including records spanning several pages.</summary>
    /// <param name="record">The record bytes, copied before returning.</param>
    /// <param name="cancellationToken">Observed before each page.</param>
    /// <exception cref="StorageTempException">A quota or free-space floor refused growth, or temporary I/O failed (CK05005).</exception>
    /// <exception cref="InvalidOperationException">The run is sealed.</exception>
    /// <exception cref="ObjectDisposedException">The run is disposed.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested; the run is disposed.</exception>
    /// <remarks>Any append failure disposes the run and releases every page it reserved.</remarks>
    public void Append(ReadOnlySpan<byte> record, CancellationToken cancellationToken = default)
        => AppendParts(record, default, default, cancellationToken);

    internal void UsePage(Memory<byte> page) { _page = page; }
    internal void AppendParts(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second, ReadOnlySpan<byte> third, CancellationToken token)
    {
        lock (Sync)
        {
            Check();
            if (_sealed) { throw new InvalidOperationException(ErrorMessages.TempRunSealed); }
            try
            {
                token.ThrowIfCancellationRequested();
                int size = checked(first.Length + second.Length + third.Length);
                WriteRecordLength(size, token);
                if (size <= FragmentSize)
                {
                    Write(first, token); Write(second, token); Write(third, token);
                }
                else
                {
                    // Sorted prefixes supply three spans. A fragment may straddle
                    // both joins and any number of physical page boundaries.
                    int remaining = size;
                    while (remaining != 0)
                    {
                        int fragment = Math.Min(FragmentSize, remaining);
                        remaining -= fragment;
                        WritePart(ref first, ref fragment, token);
                        WritePart(ref second, ref fragment, token);
                        WritePart(ref third, ref fragment, token);
                    }
                }
                RecordCount++; MaximumRecordLength = Math.Max(MaximumRecordLength, size);
                _length += 4L + size;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { DisposeAfterFailure(); throw StorageTempException.Unavailable(error); }
            catch { DisposeAfterFailure(); throw; }
        }
    }
    private void WritePart(ref ReadOnlySpan<byte> source, ref int remaining, CancellationToken token)
    {
        int count = Math.Min(source.Length, remaining);
        Write(source[..count], token);
        source = source[count..];
        remaining -= count;
    }

    private void WriteRecordLength(int size, CancellationToken token)
    {
        if (_firstRecordOffset == ushort.MaxValue) { _firstRecordOffset = (ushort)_used; }
        Span<byte> length = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(length, size);
        Write(length, token);
    }

    private void Write(ReadOnlySpan<byte> bytes, CancellationToken token)
    {
        while (!bytes.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            if (_used == 0)
            {
                Space.Reserve(_statement); _pages++;
                if (_page.IsEmpty) { _page = new byte[StorageTempSpace.PageSize]; }
                _page.Span.Clear();
            }
            int take = Math.Min(bytes.Length, PayloadSize - _used);
            bytes[..take].CopyTo(_page.Span[(HeaderSize + _used)..]);
            _used += take; bytes = bytes[take..];
            if (_used == PayloadSize) { FlushPage(); }
        }
    }
    private void FlushPage()
    {
        var page = _page.Span;
        StampPage(page);
        Space.BeforePageWrite?.Invoke();
        RandomAccess.Write(_handle, page, _writtenPages * StorageTempSpace.PageSize);
        _writtenPages++; Space.Written(); _used = 0;
        _firstRecordOffset = ushort.MaxValue;
    }

    private void StampPage(Span<byte> page)
    {
        BinaryPrimitives.WriteInt32LittleEndian(page, Magic);
        BinaryPrimitives.WriteInt32LittleEndian(page[4..], FormatVersion);
        BinaryPrimitives.WriteInt64LittleEndian(page[8..], _writtenPages);
        BinaryPrimitives.WriteUInt16LittleEndian(page[16..], (ushort)_used);
        BinaryPrimitives.WriteUInt16LittleEndian(page[18..], _firstRecordOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(page[20..], RunId);
        // The CRC covers framing as well as payload; the CRC field itself is zero while stamping.
        BinaryPrimitives.WriteUInt32LittleEndian(page[28..], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(page[28..], Crc32C.Compute(page));
    }

    /// <summary>Finishes the tail page and permits multiple independent readers.</summary>
    /// <param name="cancellationToken">Checked before flushing the tail.</param>
    /// <exception cref="StorageTempException">Temporary I/O failed (CK05005); the run is disposed.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested; the run is disposed.</exception>
    /// <exception cref="ObjectDisposedException">The run is disposed.</exception>
    public void Seal(CancellationToken cancellationToken = default)
    {
        lock (Sync)
        {
            Check();
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_sealed) { return; }
                if (_used != 0) { FlushPage(); }
                _sealed = true; _page = Memory<byte>.Empty;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { DisposeAfterFailure(); throw StorageTempException.Unavailable(error); }
            catch { DisposeAfterFailure(); throw; }
        }
    }

    /// <summary>Opens an independent reader with one private 8 KiB page.</summary>
    /// <param name="memoryGrant">At least one page; the destination is caller-owned.</param>
    /// <returns>A reader positioned before the first record.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The grant is smaller than one page.</exception>
    /// <exception cref="InvalidOperationException">The run is not sealed.</exception>
    /// <exception cref="ObjectDisposedException">The run is disposed.</exception>
    public StorageTempRunReader OpenReader(long memoryGrant)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(memoryGrant, StorageTempSpace.PageSize);
        return OpenReader(new byte[StorageTempSpace.PageSize]);
    }

    /// <summary>
    /// Opens an independent reader over the records already appended, including the current writer page.
    /// </summary>
    /// <param name="memoryGrant">At least one private 8 KiB page.</param>
    /// <returns>A reader whose end, record widths and seek bounds are fixed at the call.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The grant is less than one page.</exception>
    /// <exception cref="ObjectDisposedException">The run or its statement is disposed.</exception>
    public StorageTempRunReader OpenPrefixReader(long memoryGrant)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(memoryGrant, StorageTempSpace.PageSize);
        lock (Sync)
        {
            Check();
            return new StorageTempRunReader(this, new byte[StorageTempSpace.PageSize], prefix: true);
        }
    }

    /// <summary>Opens an independent reader at a position saved before an append.</summary>
    /// <param name="memoryGrant">At least one 8 KiB page; the destination is caller-owned.</param>
    /// <param name="position">A Position saved from this run, or its end position.</param>
    /// <returns>A reader whose next read returns the record at the saved position.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The grant is too small or the position is outside the run.</exception>
    /// <exception cref="InvalidOperationException">The run is not sealed.</exception>
    /// <exception cref="ObjectDisposedException">The run or statement is disposed.</exception>
    /// <remarks>The reader validates the saved boundary on its first read. A position inside
    /// a record or its length prefix makes that read throw <see cref="StorageTempException"/>
    /// with code CK05004 and permanently fails the reader.</remarks>
    public StorageTempRunReader OpenReader(long memoryGrant, long position)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(memoryGrant, StorageTempSpace.PageSize);
        lock (Sync)
        {
            Check();
            if (!_sealed) { throw new InvalidOperationException(ErrorMessages.TempRunUnsealed); }
            ArgumentOutOfRangeException.ThrowIfNegative(position);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(position, _length);
            return new StorageTempRunReader(this, new byte[StorageTempSpace.PageSize], position);
        }
    }
    internal StorageTempRunReader OpenReader(Memory<byte> page, bool consumePages = false)
    {
        lock (Sync)
        {
            Check();
            if (!_sealed) { throw new InvalidOperationException(ErrorMessages.TempRunUnsealed); }
            return new StorageTempRunReader(this, page) { ConsumePages = consumePages };
        }
    }
    internal void ReadPage(long index, Span<byte> destination)
    {
        Check();
        Space.BeforePageRead?.Invoke();
        if (index == _writtenPages && _used > 0)
        {
            _page.Span.CopyTo(destination);
            StampPage(destination);
            return;
        }
        int total = 0;
        while (total < destination.Length)
        {
            int read = RandomAccess.Read(_handle, destination[total..], index * StorageTempSpace.PageSize + total);
            if (read == 0) { throw StorageTempException.Damage(); }
            total += read;
        }
    }

    // Only for an exclusive, forward merge. Reuse the exhausted page buffer to
    // move the last physical page into the hole, then truncate before crediting
    // quota. The second half now lies in reverse order, with the original page
    // numbers, run identity and CRC intact. No relocation table or extra page.
    internal void ReadMergePage(long index, Span<byte> destination, CancellationToken token)
    {
        if (index > 0)
        {
            ValidateLength();
            long hole = index - 1, tail = _writtenPages - 1;
            if (hole < tail)
            {
                ReadPage(tail, destination);
                token.ThrowIfCancellationRequested();
                Space.BeforePageWrite?.Invoke();
                RandomAccess.Write(_handle, destination, hole * StorageTempSpace.PageSize);
                StorageEventSource.Log.TempPageWritten();
            }
            RandomAccess.SetLength(_handle, tail * StorageTempSpace.PageSize);
            _writtenPages = tail;
            Space.Release(_statement, StorageTempSpace.PageSize, 0, reclaimed: true);
            token.ThrowIfCancellationRequested();
        }
        ReadPage(Math.Min(index, _pages - 1 - index), destination);
    }
    internal void ValidateLength()
    {
        if (RandomAccess.GetLength(_handle) != _writtenPages * StorageTempSpace.PageSize)
        { throw StorageTempException.Damage(); }
    }
    internal void Check() { ObjectDisposedException.ThrowIf(_disposed, this); _statement.Check(); }
    /// <summary>Closes and deletes the file and releases every physical page, once.</summary>
    /// <exception cref="StorageTempException">Closing the temporary file failed (CK05005).</exception>
    public void Dispose()
    {
        lock (Sync)
        {
            if (_disposed) { return; }
            _disposed = true;
            bool reclaimed = false;
            try { _file.Dispose(); reclaimed = true; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { throw StorageTempException.Unavailable(error); }
            finally
            {
                long pending = _sealed ? 0 : _pages - _writtenPages;
                Space.Release(_statement, (_writtenPages + pending) * StorageTempSpace.PageSize, pending * StorageTempSpace.PageSize, reclaimed);
                _page = Memory<byte>.Empty; _statement.Forget(this);
            }
        }
    }
    internal void DisposeAfterFailure()
    {
        try { Dispose(); }
        catch (StorageTempException) { } // Closing already counted its own failure; preserve the first error.
    }
    private sealed class DebugView
    {
        private readonly StorageTempRun _target;
        public DebugView(StorageTempRun target) { _target = target; }
        public long RecordCount => _target.RecordCount;
        public int MaximumRecordLength => _target.MaximumRecordLength;
        public bool IsSealed => _target.IsSealed;
    }
}
