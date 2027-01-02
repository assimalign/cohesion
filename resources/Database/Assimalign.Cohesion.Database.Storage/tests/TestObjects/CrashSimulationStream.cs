using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Assimalign.Cohesion.FileSystem;

namespace Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

/// <summary>
/// A simulated file with a live image and a crash image. <see cref="CaptureDurable"/>
/// returns what would remain on disk after a power loss at that instant.
/// </summary>
/// <remarks>
/// <para>
/// In write-through mode every write is immediately durable — the worst case for a
/// steal-capable buffer pool, where the OS persists stolen page writes before the
/// transaction resolves. In the default mode only <see cref="Flush"/> makes prior
/// writes durable, which models losing journal appends that were never fsynced.
/// </para>
/// <para>
/// <b>Torn writes.</b> Streams that share a <see cref="CrashPoint"/> lose power together at
/// one scheduled write (counting every write and length change across them). In write-through
/// mode the scheduled write is torn: only a durable range starting at
/// <see cref="CrashPoint.DurableSectorOffset"/>, with
/// <see cref="CrashPoint.DurableSectors"/> whole 512-byte sectors, reaches the media,
/// the rest of its range keeps its old bytes — the old-or-new sector model PostgreSQL's
/// full-page writes and every double-buffered header assume. In flush-gated mode the write
/// never reaches the media. Every later write, length change or flush on a stream sharing the
/// point throws <see cref="SimulatedPowerLossException"/> and changes nothing durable: the
/// process is gone.
/// </para>
/// <para>
/// With a sector seed, each 512-byte sector touched by each write independently keeps
/// the previous bytes or takes the new ones. Length changes get their own draws. Only
/// a successful durable flush replaces the entire crash image with the live file.
/// Flushes themselves are crash points in this mode.
/// </para>
/// </remarks>
public sealed class CrashSimulationStream : IFileSystemFileHandle
{
    /// <summary>The sector size torn writes are cut at.</summary>
    public const int SectorSize = 512;

    private readonly MemoryStream _live = new();
    private readonly bool _writeThrough;
    private readonly CrashPoint? _crashPoint;
    private readonly string _name;
    // Bytes beyond a lost length extension can survive and become visible
    // with a later extension. Keep the crash image and its EOF separately.
    private readonly bool _sectors;
    private int _eof;
    private byte[] _durable = Array.Empty<byte>();

    /// <summary>
    /// Initializes a crash-simulation stream.
    /// </summary>
    /// <param name="writeThrough">
    /// When true, every write is immediately durable (worst-case steal); when false,
    /// writes become durable only on flush.
    /// </param>
    /// <param name="crashPoint">The scheduled power loss this stream shares, if any.</param>
    /// <param name="name">The stream's name in the crash point's write log.</param>
    public CrashSimulationStream(bool writeThrough = false, CrashPoint? crashPoint = null, string name = "stream")
    {
        _sectors = crashPoint?.SectorSeed is not null;
        _writeThrough = !_sectors && writeThrough;
        _crashPoint = crashPoint;
        _name = name;
    }

    /// <summary>
    /// Initializes a crash-simulation stream over existing durable content.
    /// </summary>
    /// <param name="content">The initial durable bytes.</param>
    /// <param name="writeThrough">Write-through durability mode.</param>
    /// <param name="crashPoint">The scheduled power loss this stream shares, if any.</param>
    /// <param name="name">The stream's name in the crash point's write log.</param>
    public CrashSimulationStream(byte[] content, bool writeThrough = false, CrashPoint? crashPoint = null, string name = "stream")
        : this(writeThrough, crashPoint, name)
    {
        _live.Write(content);
        _live.Position = 0;
        _durable = (byte[])content.Clone();
        _eof = content.Length;
    }

    /// <summary>
    /// Gets the number of flush calls observed (durability points).
    /// </summary>
    public int FlushCount { get; private set; }

    /// <summary>
    /// Gets or sets whether only a durable flush makes the stream's writes durable. False (the
    /// default) treats every flush as durable. True models a file whose ordinary flushes only hand
    /// bytes to the operating system's cache, as <c>CommitDurability.None</c> issues them: a power
    /// loss keeps nothing an fsync did not cover. Meaningful only for a flush-gated stream.
    /// </summary>
    public bool DurableFlushesOnly { get; init; }

    /// <summary>
    /// Returns the bytes that would survive a crash (power loss) right now.
    /// </summary>
    public byte[] CaptureDurable() => _sectors ? _durable[.._eof] : (byte[])_durable.Clone();

    /// <summary>
    /// Returns the live (post-crash-lost) content, for assertions on what was pending.
    /// </summary>
    public byte[] CaptureLive() => _live.ToArray();

    /// <inheritdoc />
    public bool SupportsDurableFlush => true;

    /// <inheritdoc />
    public long Length => _live.Length;

    /// <inheritdoc />
    public void Flush(bool durable = false)
    {
        _crashPoint?.ThrowIfCrashed();
        if ((_sectors || _crashPoint?.CountFlushes == true)
            && _crashPoint!.Next(_name, durable ? "Sync" : "Flush", 0, 0))
        {
            throw new SimulatedPowerLossException();
        }

        // Preserve the fixture's flush-gated persistence, including ordinary
        // flushes. Durable requests now have an explicit, simulated contract.
        FlushCount++;
        if (durable || (!_sectors && !DurableFlushesOnly))
        {
            _durable = _live.ToArray();
            _eof = _durable.Length;
        }
        _crashPoint?.Flushed?.Invoke(_name, durable);
    }

    /// <inheritdoc />
    public int Read(Span<byte> buffer, long offset)
    {
        _live.Position = offset;
        return _live.Read(buffer);
    }

    /// <inheritdoc />
    public ValueTask<int> ReadAsync(Memory<byte> buffer, long offset, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new ValueTask<int>(Read(buffer.Span, offset));
    }

    /// <inheritdoc />
    public void SetLength(long value)
    {
        bool crash = _crashPoint?.Next(_name, "SetLength", value, 0) == true;
        if (_sectors && _crashPoint!.Keep())
        {
            _eof = checked((int)value);
            Array.Resize(ref _durable, _eof);
        }
        if (crash)
        {
            throw new SimulatedPowerLossException();
        }

        _live.SetLength(value);

        if (_writeThrough)
        {
            _durable = _live.ToArray();
        }
    }

    /// <inheritdoc />
    public void Write(ReadOnlySpan<byte> buffer, long offset)
    {
        bool crash = _crashPoint?.Next(_name, "Write", offset, buffer.Length) == true;
        if (_sectors)
        {
            // Decide separately for every write, even when two writes touch
            // the same sector. A lost slice leaves the previous bytes in place.
            int end = checked((int)(offset + buffer.Length));
            if (_durable.Length < end) { Array.Resize(ref _durable, end); }
            if (end > _live.Length && _crashPoint!.Keep()) { _eof = end; }
            for (int at = (int)offset; at < end;)
            {
                int count = Math.Min(end - at, SectorSize - at % SectorSize);
                if (_crashPoint!.Keep())
                {
                    buffer.Slice(at - (int)offset, count).CopyTo(_durable.AsSpan(at));
                }
                at += count;
            }
        }
        if (crash)
        {
            if (_writeThrough)
            {
                int start = Math.Min(buffer.Length, _crashPoint!.DurableSectorOffset * SectorSize);
                int durable = Math.Min(buffer.Length - start, _crashPoint.DurableSectors * SectorSize);
                if (durable > 0)
                {
                    long end = offset + start + durable;
                    if (_durable.Length < end)
                    {
                        Array.Resize(ref _durable, (int)end);
                    }

                    buffer.Slice(start, durable).CopyTo(_durable.AsSpan((int)offset + start));
                }
            }

            throw new SimulatedPowerLossException();
        }

        _live.Position = offset;
        _live.Write(buffer);

        if (_writeThrough)
        {
            _durable = _live.ToArray();
        }
    }

    /// <inheritdoc />
    public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, long offset, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Write(buffer.Span, offset);
        return default;
    }

    /// <inheritdoc />
    public ValueTask FlushAsync(bool durable, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Flush(durable);
        return default;
    }

    /// <inheritdoc />
    public void Dispose() => _live.Dispose();

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _live.DisposeAsync();
}
