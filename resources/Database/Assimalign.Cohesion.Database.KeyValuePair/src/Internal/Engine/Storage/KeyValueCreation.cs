using System;
using System.Globalization;
using System.IO;

using Assimalign.Cohesion.Database.KeyValuePair.Storage;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;

using SlotFormat = Assimalign.Cohesion.Database.Storage.Internal.StorageHeaderSlotFormat;

namespace Assimalign.Cohesion.Database.KeyValuePair.Internal;

// Storage verifies page zero and selects the usable slot when opening. Only the
// first generation permits bootstrap. A torn write of slot 1 must not masquerade
// as a completed checkpoint just because the generation field reached disk.
internal static class KeyValueCreation
{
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

    internal static void Validate(string name, KeyValueStorage view, bool resume)
    {
        DatabaseRecoveryPreflight.AssertRecovered(view);
        var catalog = KeyValueCatalog.Open(view);
        KeyValueDatabase.ThrowIfFormatIsNotCurrent(name, catalog);
        CheckState(name, view, catalog, resume);
        KeyValueDatabase.EnsureIndexFormats(name, view, catalog);
    }

    internal static void CheckState(string name, KeyValueStorage storage, KeyValueCatalog catalog, bool resume)
    {
        Span<byte> page0 = stackalloc byte[Page.Size];
        ReadSlot(storage.Data, 0, page0);
        ReadSlot(storage.Data, 1, page0);
        SlotFormat.TryReadSlot(page0, 0, out var first);
        SlotFormat.TryReadSlot(page0, 1, out var second);
        bool registered = catalog.GetIndexRegistrations().Count != 0;
        var newest = first.Generation >= second.Generation ? first : second;
        if (newest.Generation > 1)
        {
            if (resume)
            {
                throw DatabaseException.CreateEngineFailure("CK03001",
                    string.Format(CultureInfo.CurrentCulture, ErrorMessages.EngineCreateDatabaseFilesDatabase, name));
            }
            if (newest.TotalPageCount > storage.PageManager.PageCount || !registered) { throw Invalid(name); }
            return;
        }

        if (first.Generation != 1 || first.LsnFloor != 0 || first.SequenceFloor != 0 || first.TotalPageCount != 2 ||
            catalog.HasRegistrationRecord != registered || storage.PageManager.PageCount < 2)
        {
            throw Invalid(name);
        }

        // A partial final header is resumable only with the fully published
        // registration and its journal. Never infer a fresh database from loss
        // of the second slot or from an empty catalog on an established database.
        if (!registered && page0.Slice(SlotFormat.Slot1Offset, SlotFormat.SlotSize).ContainsAnyExcept((byte)0))
        {
            throw Invalid(name);
        }
        int commits = 0;
        foreach (var record in storage.WriteAheadJournal.ReadSequential())
        {
            if (record.Type == JournalRecordType.Checkpoint) { throw Invalid(name); }
            if (record.Type == JournalRecordType.CommitTransaction) { ++commits; }
        }
        // The stats/tree bracket and logical end precede the marker. Registration
        // needs one more commit. Repeated attempts can leave additional commits.
        if (registered && commits < 4 || catalog.HasFormatMarker && commits < 3)
        {
            throw Invalid(name);
        }
        ValidatePrefix(name, storage, catalog.HasFormatMarker, commits);
        if (!resume)
        {
            throw DatabaseException.CreateEngineFailure("CV06106",
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.DatabaseBootstrapIncomplete, name));
        }
    }

    private static void ValidatePrefix(string name, KeyValueStorage storage, bool marked, int commits)
    {
        bool statistics = false;
        for (long i = 1; i < storage.PageManager.PageCount; ++i)
        {
            var id = (PageId)i;
            if (!storage.FreeSpaceMap.IsAllocated(id))
            {
                if (i == 1) { throw Invalid(name); }
                continue;
            }
            using var handle = storage.PageManager.GetPage(id);
            var page = handle.Page;
            if (i == 1)
            {
                if (page.Type != PageType.Data || page.OwnerId != 0) { throw Invalid(name); }
                int count = new SlottedPage(page).SlotCount;
                if (count == 0 && !marked) { continue; }
                if (commits == 0 || count != 1 || KeyValueStatisticsRecord.Read(storage) != (0L, 0L)) { throw Invalid(name); }
                statistics = true;
            }
            else if (!statistics) { throw Invalid(name); }
            else if (page.Type == PageType.Index)
            {
                if (page.OwnerId <= 1 || page.OwnerId > long.MaxValue) { throw Invalid(name); }
            }
            else if (page.Type != PageType.Data || page.OwnerId != KeyValueStorage.CatalogOwner)
            {
                throw Invalid(name);
            }
        }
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

    private static DatabaseException Invalid(string name)
        => DatabaseException.CreateEngineFailure("CV06104",
            string.Format(CultureInfo.CurrentCulture, ErrorMessages.DatabaseBootstrapInvalid, name));
}
