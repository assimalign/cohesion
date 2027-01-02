using System;
using System.IO;
using System.Linq;

namespace Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

// Counts the reads and writes of one file, and keeps its bytes readable after an engine closes it.
internal sealed class CountingMemoryStream : MemoryStream
{
    internal CountingMemoryStream(byte[] bytes)
    {
        base.Write(bytes, 0, bytes.Length);
        Position = 0;
        Writes = 0;
    }

    /// <summary>
    /// Counts read-ahead into the spare extent on the initial verification only.
    /// Later passes read the verified prefix, including any overlap of chunks.
    /// </summary>
    internal static long JournalReadBytes(byte[] image, int passes)
    {
        if (passes == 0) { return 0; }
        using var file = new CountingMemoryStream(image);
        using var journal = StorageJournal.Create(file);
        _ = journal.Length;
        // A standalone journal locates its last checkpoint between reading
        // the directory and rewinding for analysis. Storage has the data
        // header, so neither charge this extra pass nor cancel inside it.
        long initial = file._directoryBytes + file.BytesRead - file._firstRewind;
        if (passes == 1) { return initial; }
        long beforeReplay = file.BytesRead;
        _ = journal.ReadSequential().Count();
        return initial + (passes - 1) * (file.BytesRead - beforeReplay);
    }

    private long _directoryBytes;
    private long _firstRewind;
    internal int Writes { get; private set; }
    internal long BytesRead { get; private set; }
    internal Action? BytesReading { get; set; }
    internal Action? Written { get; set; }

    public override int Read(Span<byte> buffer)
    {
        BytesReading?.Invoke();
        int count = base.Read(buffer);
        if (BytesRead == _directoryBytes && count == JournalFrames.PieceHeader)
        {
            _directoryBytes += count;
        }
        BytesRead += count;
        return count;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        if (_firstRewind == 0 && origin == SeekOrigin.Begin && offset == 0) { _firstRewind = BytesRead; }
        return base.Seek(offset, origin);
    }

    public override void Write(ReadOnlySpan<byte> buffer) => Write(buffer.ToArray(), 0, buffer.Length);

    public override void Write(byte[] buffer, int offset, int count)
    {
        Writes++;
        base.Write(buffer, offset, count);
        Written?.Invoke();
    }

    public override void SetLength(long value)
    {
        Writes++;
        base.SetLength(value);
    }
}
