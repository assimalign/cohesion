using System;
using System.Globalization;
using System.IO;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;

using SlotFormat = Assimalign.Cohesion.Database.Storage.Internal.StorageHeaderSlotFormat;

// Deviates from RootNamespace because each engine compiles the same file checks.
namespace Assimalign.Cohesion.Database;

internal static class DatabaseCreation
{
    // An ordinary open of a complete database keeps the model's existing sharing policy.
    // Provisioning a declaration also checks for a live creator before opening the files.
    internal static void CheckFiles(string name, string directory, string set, bool create, bool declared,
        Func<string, bool, DatabaseException> refuse, bool reportMissingPrimary = false)
    {
        try
        {
            // Directory.Exists also returns false for denied access. Treat only a
            // genuinely missing directory as free to create.
            FileAttributes attributes;
            try { attributes = File.GetAttributes(directory); }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return; }
            if ((attributes & FileAttributes.Directory) == 0)
            {
                throw DatabaseFileLease.UnsafeDirectory(name);
            }

            var primary = DatabaseFileNames.GetFiles(string.Empty, set);
            if (Complete(directory, set))
            {
                if (declared) { DatabaseFileLease.CheckBusy(name, directory, key => BelongsTo(key, primary)); }
                return;
            }

            bool removed = false;
            Action<DatabaseFileLease> inspect = lease =>
            {
                long? dataLength = lease.Length(primary.Data);
                bool hasData = dataLength.HasValue;
                if (dataLength > Page.Size)
                {
                    if (lease.Length(primary.Journal) is null || lease.Length(primary.Backup) is null)
                    {
                        throw refuse(name, true);
                    }
                    return;
                }

                bool safe = CanRestart(lease, primary);
                if (safe && declared && create)
                {
                    // Every subset still meets the same test after a crash. Retain the primary
                    // name until the end to keep competing creators from claiming it mid-cleanup.
                    var files = lease.RequireExclusive();
                    foreach (var (key, file) in files)
                    {
                        if (key != primary.Data) { File.Delete(file.Name); }
                    }
                    if (files.TryGetValue(primary.Data, out var data)) { File.Delete(data.Name); }
                    removed = true;
                    return;
                }

                var failure = refuse(name, !safe);
                if (!hasData && reportMissingPrimary)
                {
                    failure = DatabaseException.CreateEngineFailure("CK06004", DatabaseFileNames.GetLeftoverRefusal(name, directory));
                }
                if (!hasData && !safe)
                {
                    string message = string.Format(CultureInfo.CurrentCulture, EngineErrorMessages.DatabaseFilesWithoutData, name);
                    failure = DatabaseException.CreateEngineFailure(failure.Diagnostics[0].Code!, message);
                }
                if (!create && (!hasData || safe && declared))
                {
                    // The builder retries absence through create, which takes fresh locks and rechecks.
                    throw new DatabaseNotFoundException(failure.Message, failure.Diagnostics, failure);
                }
                throw failure;
            };

            // A refused open of a database whose data is past its first page opens none of
            // its files: it classifies the same listing without a handle (#1238).
            var data = new FileInfo(Path.Combine(directory, primary.Data));
            if (!declared && data.Exists && data.Length > Page.Size) { DatabaseFileLease.WithListing(name, directory, inspect); }
            else { DatabaseFileLease.WithFiles(name, directory, inspect); }
            if (removed) { DatabaseFileLease.RemoveDirectory(name, directory); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw DatabaseFileLease.UnsafeDirectory(name, error);
        }
    }

    private static bool Complete(string directory, string set)
    {
        var paths = DatabaseFileNames.GetFiles(directory, set);
        var data = new FileInfo(paths.Data);
        return data.Exists && !DatabaseFileLease.IsLink(data) && data.Length > Page.Size
            && File.Exists(paths.Journal) && File.Exists(paths.Backup);
    }

    private static bool BelongsTo(string key, DatabaseFileNames.FileSetPaths set)
        => key == set.Data || key == set.Journal || key == set.Backup;

    // A first create flushes two pages before use. A nonempty log or backup can contain
    // the only surviving commit, even when its own data file has disappeared.
    private static bool CanRestart(DatabaseFileLease lease, DatabaseFileNames.FileSetPaths primary)
    {
        foreach (string key in lease.Names)
        {
            if (key == primary.Data)
            {
                if (lease.Length(key) > Page.Size) { return false; }
            }
            else if (key == primary.Journal || key == primary.Backup)
            {
                if (lease.Length(key) != 0) { return false; }
            }
            else { return false; }
        }
        return true;
    }

    // A verified generation above one proves that the creation checkpoint finished.
    // The storage open still decides which slot is usable for recovery.
    internal static bool NeedsValidation(StorageStream data)
    {
        Span<byte> page0 = stackalloc byte[Page.Size];
        for (int index = 0; index < 2; ++index)
        {
            ReadSlot(data, index, page0);
            if (SlotFormat.TryReadSlot(page0, index, out var slot) && slot.Generation > 1) { return false; }
        }
        return true;
    }

    // The model supplies its last creation record and validates its own prefix.
    // An established database needs no prefix check. Otherwise return the number
    // of commits available to account for the creation records in the recovered view.
    // Compare the checkpoint with the physical primary. A read-only recovery
    // view may extend past its end when a journal image supplies a later page.
    internal static int? CheckState(string name, StorageStream primary, StorageJournal journal, bool published,
        bool resume, string alreadyExists, Func<string, DatabaseException> invalid)
    {
        Span<byte> page0 = stackalloc byte[Page.Size];
        ReadSlot(primary, 0, page0);
        ReadSlot(primary, 1, page0);
        SlotFormat.TryReadSlot(page0, 0, out var first);
        SlotFormat.TryReadSlot(page0, 1, out var second);
        var newest = first.Generation >= second.Generation ? first : second;
        if (newest.Generation > 1)
        {
            if (resume)
            {
                throw DatabaseException.CreateEngineFailure("CK03001",
                    string.Format(CultureInfo.CurrentCulture, alreadyExists, name));
            }
            if (newest.TotalPageCount > primary.Length / Page.Size || !published) { throw invalid(name); }
            return null;
        }

        if (first.Generation != 1 || first.LsnFloor != 0 || first.SequenceFloor != 0 || first.TotalPageCount != 2 ||
            primary.Length < 2L * Page.Size)
        {
            throw invalid(name);
        }

        // A partial final header requires the model's last creation record
        // and the commits that published the prefix.
        if (!published && page0.Slice(SlotFormat.Slot1Offset, SlotFormat.SlotSize).ContainsAnyExcept((byte)0))
        {
            throw invalid(name);
        }
        int commits = 0;
        foreach (var record in journal.ReadSequential())
        {
            if (record.Type == JournalRecordType.Checkpoint) { throw invalid(name); }
            if (record.Type == JournalRecordType.CommitTransaction) { ++commits; }
        }
        return commits;
    }

    private static void ReadSlot(StorageStream data, int index, Span<byte> page0)
    {
        int offset = SlotFormat.SlotOffset(index);
        var slot = page0.Slice(offset, SlotFormat.SlotSize);
        // Let Storage evaluate journal coverage if one block cannot be read.
        // An unreadable second slot must never look unwritten.
        try
        {
            int total = 0;
            while (total < slot.Length)
            {
                int read = data.Read(slot[total..], offset + total);
                if (read == 0) { slot.Fill(byte.MaxValue); return; }
                total += read;
            }
        }
        catch (Exception error) when (error is IOException or StorageIOException)
        {
            slot.Fill(byte.MaxValue);
        }
    }

    internal static StorageStream Borrow(StorageStream source) => new(new ProbeStream(source));

    // Independent cursors keep journal scans and recovered page reads from moving
    // the underlying streams. Disposing the view leaves ownership with the strategy.
    [System.Diagnostics.DebuggerDisplay("ProbeStream {Position}")]
    [System.Diagnostics.DebuggerTypeProxy(typeof(ProbeStream.DebugView))]
    private sealed class ProbeStream : Stream
    {
        private readonly StorageStream _source;

        internal ProbeStream(StorageStream source) => _source = source;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _source.Length;
        public override long Position { get; set; }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            int count = _source.Read(buffer, Position);
            Position += count;
            return count;
        }

        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(Position + offset),
            SeekOrigin.End => checked(Length + offset),
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        // Inspecting Length would access the borrowed handle.
        private sealed class DebugView
        {
            private readonly ProbeStream _target;

            public DebugView(ProbeStream target) => _target = target;

            public long Position => _target.Position;
            public bool CanRead => _target.CanRead;
            public bool CanWrite => _target.CanWrite;
            public bool CanSeek => _target.CanSeek;
        }
    }
}
