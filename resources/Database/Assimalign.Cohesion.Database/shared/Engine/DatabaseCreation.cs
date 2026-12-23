using System;
using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;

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
        long unfinishedGeneration, Func<string, bool, DatabaseException> refuse, bool reportMissingPrimary = false)
    {
        try
        {
            if (DatabaseFileLease.Lookup(name, directory) is not { } attributes) { return; }
            if ((attributes & FileAttributes.Directory) == 0)
            {
                throw DatabaseFileLease.UnsafeDirectory(name);
            }

            var paths = DatabaseFileNames.GetFiles(directory, set);
            var data = new FileInfo(paths.Data);
            var journal = new FileInfo(paths.Journal);
            var backup = new FileInfo(paths.Backup);
            bool regular = data.Exists && !DatabaseFileLease.IsLink(data);
            bool mayRestart = regular && data.Length <= 2L * Page.Size &&
                (!journal.Exists || journal.Length == 0) && (!backup.Exists || backup.Length == 0) &&
                LooksEmpty(name, data.FullName, unfinishedGeneration);
            bool established = regular && data.Length >= 2L * Page.Size && !mayRestart;
            if (established && journal.Exists && backup.Exists)
            {
                if (declared)
                {
                    var primary = DatabaseFileNames.GetFiles(string.Empty, set);
                    DatabaseFileLease.CheckBusy(name, directory, key => BelongsTo(key, primary));
                }
                return;
            }

            InspectFiles(name, directory, set, create, declared, unfinishedGeneration, refuse, reportMissingPrimary,
                mayRestart, listingOnly: !declared && established);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw DatabaseFileLease.UnsafeDirectory(name, error);
        }
    }

    internal static void InspectFiles(string name, string directory, string set, bool create, bool declared,
        long unfinishedGeneration, Func<string, bool, DatabaseException> refuse, bool reportMissingPrimary,
        bool mayRestart, bool listingOnly = false)
    {
        var primary = DatabaseFileNames.GetFiles(string.Empty, set);
        bool removed = false;
        Action<DatabaseFileLease> inspect = lease =>
        {
            long? dataLength = lease.Length(primary.Data);
            bool hasData = dataLength.HasValue;
            long? journal = lease.Length(primary.Journal);
            long? backup = lease.Length(primary.Backup);
            bool empty = !hasData || dataLength <= 2L * Page.Size && journal is null or 0 && backup is null or 0 &&
                (lease.HeldFile(primary.Data) is { } held ? EmptyPrimary(held, unfinishedGeneration) : mayRestart);

            // A creator may have finished since the first look. An occupied set
            // with every file present belongs to the normal storage open.
            if (dataLength >= 2L * Page.Size && journal.HasValue && backup.HasValue && !empty)
            {
                return;
            }

            bool safe = empty && CanRestart(lease, primary);
            if (safe && declared && create)
            {
                // Every subset still meets the same test after a crash. Retain the primary
                // name until the end to keep competing creators from claiming it mid-cleanup.
                var files = lease.RequireExclusive();
                foreach (var (key, file) in files)
                {
                    if (key != primary.Data) { File.Delete(file.Name); }
                }
                if (files.TryGetValue(primary.Data, out var fileToDelete)) { File.Delete(fileToDelete.Name); }
                removed = true;
                return;
            }

            var failure = refuse(name, !safe);
            if (!hasData && !safe)
            {
                string message = string.Format(CultureInfo.CurrentCulture, EngineErrorMessages.DatabaseFilesWithoutData, name);
                failure = DatabaseException.CreateEngineFailure(reportMissingPrimary ? "CK06004" : failure.Diagnostics[0].Code!, message);
            }
            if (!create && (!hasData || safe && declared))
            {
                // The builder retries absence through create, which takes fresh locks and rechecks.
                throw new DatabaseNotFoundException(failure.Message, failure.Diagnostics, failure);
            }
            throw failure;
        };

        // An ordinary refusal for a missing sidecar on an established
        // database needs just the listing, without an exclusive lease (#1238).
        if (listingOnly)
        {
            DatabaseFileLease.WithListing(name, directory, inspect);
        }
        else { DatabaseFileLease.WithFiles(name, directory, inspect); }
        if (removed) { DatabaseFileLease.RemoveDirectory(name, directory); }
    }

    // The first look cannot authorize deletion. A sharing conflict identifies
    // another owner. Other read failures leave the decision to the storage open.
    private static bool LooksEmpty(string name, string path, long unfinishedGeneration)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var file = new FileStream(handle, FileAccess.Read, bufferSize: 1);
            return EmptyPrimary(file, unfinishedGeneration);
        }
        catch (IOException error) when (DatabaseFileLease.IsSharingConflict(error))
        {
            throw DatabaseFileLease.Busy(name, error);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool EmptyPrimary(FileStream data, long unfinishedGeneration)
    {
        long length = data.Length;
        if (length > 2L * Page.Size) { return false; }
        Span<byte> page = stackalloc byte[Page.Size];
        var header = page[..(int)Math.Min(length, Page.Size)];
        data.ReadExactly(header);
        // A verified slot in a shortened file is evidence of truncation. Creation
        // always extends to two pages before issuing the first header.
        if (HasVerifiedSlot(header, length == 2L * Page.Size ? unfinishedGeneration : 0)) { return false; }

        // Creation can write page one's header, but only a record can use its body.
        const int start = Page.Size + Page.HeaderSize;
        if (length <= start) { return true; }
        var body = page[..((int)length - start)];
        data.Position = start;
        data.ReadExactly(body);
        return !body.ContainsAnyExcept((byte)0);
    }

    private static bool BelongsTo(string key, DatabaseFileNames.FileSetPaths set)
        => key == set.Data || key == set.Journal || key == set.Backup;

    // With the primary checked, require an otherwise empty directory.
    // A sidecar may contain the only surviving copy of a commit.
    private static bool CanRestart(DatabaseFileLease lease, DatabaseFileNames.FileSetPaths primary)
    {
        foreach (string key in lease.Names)
        {
            if (!BelongsTo(key, primary) || key != primary.Data && lease.Length(key) != 0) { return false; }
        }
        return true;
    }

    private static bool HasVerifiedSlot(ReadOnlySpan<byte> page0, long after)
    {
        for (int index = 0; index < 2; ++index)
        {
            if (SlotFormat.TryReadSlot(page0, index, out var slot) && slot.Generation > after) { return true; }
        }
        return false;
    }

    // Either slot can prove creation finished. Only Storage decides whether
    // the journal covers the slot it uses for recovery.
    internal static bool IsComplete(StorageStream data)
        => IsComplete(data, stackalloc byte[Page.Size], out _);

    private static bool IsComplete(StorageStream data, Span<byte> page0, out long pageCount)
    {
        Exception? failure = null;
        long generation = 1;
        pageCount = 0;
        for (int index = 0; index < 2; ++index)
        {
            try { ReadSlot(data, index, page0); }
            catch (Exception error) when (error is IOException or StorageIOException or UnauthorizedAccessException)
            {
                failure ??= error;
                continue;
            }
            if (SlotFormat.TryReadSlot(page0, index, out var slot) && slot.Generation > generation)
            {
                generation = slot.Generation;
                pageCount = slot.TotalPageCount;
            }
        }
        if (generation > 1) { return true; }
        if (failure is not null) { ExceptionDispatchInfo.Throw(failure); }
        return false;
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
        if (IsComplete(primary, page0, out long pageCount))
        {
            if (resume)
            {
                throw DatabaseException.CreateEngineFailure("CK03001",
                    string.Format(CultureInfo.CurrentCulture, alreadyExists, name));
            }
            if (pageCount > primary.Length / Page.Size || !published) { throw invalid(name); }
            return null;
        }

        if (!SlotFormat.TryReadSlot(page0, 0, out var first) || first.Generation != 1 ||
            first.LsnFloor != 0 || first.SequenceFloor != 0 || first.TotalPageCount != 2 || primary.Length < 2L * Page.Size)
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
        int total = 0;
        while (total < slot.Length)
        {
            int read = data.Read(slot[total..], offset + total);
            // A short slot cannot verify or establish that slot one is empty.
            if (read == 0) { slot.Fill(byte.MaxValue); return; }
            total += read;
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
