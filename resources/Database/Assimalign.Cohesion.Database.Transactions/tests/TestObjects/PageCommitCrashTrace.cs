using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Image = (byte[] Data, byte[] Journal);

namespace Assimalign.Cohesion.Database.Transactions.Tests.TestObjects;

// Record a single schedule, including the point where a checkpoint worker stops in WRITE.
// I/O is serialized by the test at that stop. Each operation's input is the preceding
// operation's output, so we can lose a sector in the middle while keeping both ends.
internal sealed class PageCommitCrashTrace
{
    private const int sector = CrashSimulationStream.SectorSize;
    private readonly List<Operation> _operations = [];
    private readonly CrashSimulationStream _data;
    private readonly CrashSimulationStream _journal;
    private readonly CrashPoint _point;

    internal PageCommitCrashTrace(Image? image = null, Action<string, bool>? flushed = null)
    {
        _point = new CrashPoint { CountFlushes = true, Flushed = flushed };
        _data = new CrashSimulationStream(image?.Data ?? [], true, _point, "data");
        _journal = new CrashSimulationStream(image?.Journal ?? [], true, _point, "journal");
        _point.CrashWhen = (file, kind, offset, length) =>
        {
            _operations.Add(new(file, kind, checked((int)offset), length, Capture()));
            return false;
        };
    }

    internal int Count => _operations.Count;

    internal UndoTestStorage Open(bool reopen) =>
        new(StorageModel.Custom, _data, _journal, reopen, poolCapacity: 8);

    internal Image Capture() => (_data.CaptureDurable(), _journal.CaptureDurable());

    // Start after a durable seed, or at the first I/O of OpenExisting for a second loss.
    internal IEnumerable<(int Index, string At, Image Disk)> Crashes(int first = 0)
    {
        Image forced = _operations[first].Before;
        for (int i = first; i < Count; i++)
        {
            var op = _operations[i];
            string at = $"#{i} {op.File} {op.Kind} {op.Offset}+{op.Length}";
            Image after = i + 1 < Count ? _operations[i + 1].Before : Capture();
            yield return (i, $"{at}, before", op.Before);
            yield return (i, $"{at}, after", after);

            bool flush = op.Kind is "Sync" or "Flush";
            if (!flush && op.Kind != "Write") { continue; }

            // At a flush the device can lose any sector changed since the last
            // successful sync. A write-through cut only tears the current write.
            byte[] before = FileBytes(flush ? forced : op.Before);
            byte[] written = FileBytes(after);
            if (flush)
            {
                yield return (i, $"{at}, unforced", Replace(after, before));
                if (op.Kind == "Sync") { forced = Replace(forced, written); }
            }

            // Count physical sectors, including partial sectors at each edge.
            // Length changes have their own before and after cuts.
            int start = flush ? 0 : op.Offset / sector * sector;
            int end = flush ? written.Length : op.Offset + op.Length;
            int changed = 0;
            for (int offset = start; offset < end; offset += sector)
            {
                int length = Math.Min(sector, written.Length - offset);
                int oldLength = Math.Clamp(before.Length - offset, 0, length);
                if (flush && oldLength == length &&
                    before.AsSpan(offset, length).SequenceEqual(written.AsSpan(offset, length)))
                {
                    continue;
                }

                // The before image covers zero sectors and the after image every
                // prefix longer than this write or flush.
                if (++changed is 1 or 7 or 15)
                {
                    int limit = offset + length;
                    byte[] prefix = new byte[Math.Max(before.Length, limit)];
                    before.CopyTo(prefix, 0);
                    written.AsSpan(0, limit).CopyTo(prefix);
                    yield return (i, $"{at}, {changed} sectors", Replace(after, prefix));
                }

                byte[] torn = (byte[])written.Clone();
                torn.AsSpan(offset, length).Clear();
                if (oldLength > 0) { before.AsSpan(offset, oldLength).CopyTo(torn.AsSpan(offset)); }
                yield return (i, $"{at}, lost sector {offset / sector}", Replace(after, torn));
            }

            byte[] FileBytes(Image image) => op.File == "data" ? image.Data : image.Journal;
            Image Replace(Image image, byte[] file) =>
                op.File == "data" ? (file, image.Journal) : (image.Data, file);
        }
    }

    private readonly record struct Operation(
        string File, string Kind, int Offset, int Length, Image Before);
}
