using System;
using System.IO;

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
    /// Later passes can read at most the verified prefix.
    /// </summary>
    internal static long JournalReadBytes(byte[] image, int passes)
    {
        if (passes == 0) { return 0; }
        using var file = new CountingMemoryStream(image);
        using var journal = StorageJournal.Create(file);
        long used = journal.Length;
        return file.BytesRead + (passes - 1) * used;
    }

    internal int Writes { get; private set; }
    internal long BytesRead { get; private set; }
    internal Action? BytesReading { get; set; }
    internal Action? Written { get; set; }

    public override int Read(Span<byte> buffer)
    {
        BytesReading?.Invoke();
        int count = base.Read(buffer);
        BytesRead += count;
        return count;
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
