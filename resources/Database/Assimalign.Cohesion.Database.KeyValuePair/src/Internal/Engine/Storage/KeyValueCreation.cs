using System;
using System.Globalization;

using Assimalign.Cohesion.Database.KeyValuePair.Storage;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.KeyValuePair.Internal;

internal static class KeyValueCreation
{
    internal static void Validate(string name, KeyValueStorage view, StorageStream primary, bool resume)
    {
        DatabaseRecoveryPreflight.AssertRecovered(view);
        var catalog = KeyValueCatalog.Open(view);
        KeyValueDatabase.ThrowIfFormatIsNotCurrent(name, catalog);
        CheckState(name, view, primary, catalog, resume);
        KeyValueDatabase.EnsureIndexFormats(name, view, catalog);
    }

    internal static void CheckState(string name, KeyValueStorage storage, StorageStream primary, KeyValueCatalog catalog, bool resume)
    {
        bool registered = catalog.GetIndexRegistrations().Count != 0;
        int? count = DatabaseCreation.CheckState(name, primary, storage.WriteAheadJournal, registered, resume,
            ErrorMessages.EngineCreateDatabaseFilesDatabase, Invalid);
        if (count is not int commits) { return; }
        if (catalog.HasRegistrationRecord != registered) { throw Invalid(name); }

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

    private static DatabaseException Invalid(string name)
        => DatabaseException.CreateEngineFailure("CV06104",
            string.Format(CultureInfo.CurrentCulture, ErrorMessages.DatabaseBootstrapInvalid, name));
}
