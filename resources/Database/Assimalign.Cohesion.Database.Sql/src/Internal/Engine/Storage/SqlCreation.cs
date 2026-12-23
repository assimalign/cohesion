using System;
using System.Globalization;
using System.IO;
using System.Linq;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal static class SqlCreation
{
    internal static void Validate(string name, SqlStorage view, StorageStream primary, bool resume)
    {
        DatabaseRecoveryPreflight.AssertRecovered(view);
        Load(name, view, primary, resume);
    }

    internal static SqlCatalog Load(string name, SqlStorage storage, StorageStream primary, bool resume)
    {
        SqlCatalog catalog;
        try { catalog = SqlCatalog.Open(storage); }
        catch (Exception error) when (error is SqlCatalogException or ArgumentException or InvalidDataException)
        {
            // A malformed record can precede the marker in physical order.
            if (ReadFormatVersionAfterCatalogFailure(storage) is { } version)
            {
                SqlDatabase.ThrowIfFormatIsNotCurrent(name, version);
            }
            if (DatabaseCreation.NeedsValidation(primary)) { throw Invalid(name); }
            throw;
        }

        bool marked = catalog.RecordSpaceFormatVersion != 0;
        if (marked) { SqlDatabase.ThrowIfFormatIsNotCurrent(name, catalog.RecordSpaceFormatVersion); }
        if (DatabaseCreation.CheckState(name, primary, storage.WriteAheadJournal, marked, resume,
            ErrorMessages.DatabaseAlreadyExists, Invalid) is int commits)
        {
            ValidatePrefix(name, storage, catalog, marked, commits);
            if (!resume)
            {
                throw new SqlDataStorageFormatException(string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.DatabaseBootstrapIncomplete, name), "CS03401") { CanResume = true };
            }
        }
        SqlDatabase.EnsureIndexFormats(name, storage, catalog);
        return catalog;
    }

    private static void ValidatePrefix(string name, SqlStorage storage, SqlCatalog catalog, bool marked, int commits)
    {
        var id = (PageId)1;
        if (storage.Data.Length != 2L * Page.Size || storage.PageManager.PageCount != 2 || !storage.FreeSpaceMap.IsAllocated(id))
        {
            throw Invalid(name);
        }
        using (var handle = storage.PageManager.GetPage(id))
        {
            if (handle.Page.Type != PageType.Data || handle.Page.OwnerId != SqlStorage.CatalogOwner) { throw Invalid(name); }
        }

        bool counter = false;
        bool collation = false;
        bool schema = false;
        using var records = storage.GetUnitIterator(SqlStorage.CatalogOwner);
        while (records.MoveNext())
        {
            var reader = new DatabaseKeyReader(SqlStorage.CatalogPayload(records.Current.Data).Span);
            switch (reader.ReadInt32())
            {
                case SqlCatalog.CounterRecordKind:
                    if (reader.ReadInt64() != 1 || reader.ReadInt64() < 0 || !reader.IsAtEnd) { throw Invalid(name); }
                    counter = true;
                    break;
                case SqlCatalog.DefaultCollationRecordKind when !collation:
                    collation = true;
                    break;
                case SqlCatalog.NamespaceRecordKind when !schema:
                    if (catalog.Namespaces is not [{ Name: SqlNamespaces.DefaultName, Owner: DatabaseObjectOwner.Adhoc, OwningSchema: null }])
                    { throw Invalid(name); }
                    schema = true;
                    break;
                case SqlCatalog.RecordSpaceFormatKind:
                    break;
                default:
                    throw Invalid(name);
            }
        }

        // The collation and namespace writes each persist the counter in the
        // same bracket. A resume can replace the collation and add a commit.
        if (marked && !schema || counter != (collation || schema) ||
            commits < (collation ? 1 : 0) + (schema ? 1 : 0) + (marked ? 1 : 0))
        {
            throw Invalid(name);
        }
    }

    private static SqlDataStorageFormatException Invalid(string name)
        => new(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DatabaseBootstrapInvalid, name), "CS03401");

    private static int? ReadFormatVersionAfterCatalogFailure(SqlStorage storage)
    {
        try
        {
            int? version = null;
            using var iterator = storage.GetUnitIterator(SqlStorage.CatalogOwner);
            while (iterator.MoveNext())
            {
                var reader = new DatabaseKeyReader(SqlStorage.CatalogPayload(iterator.Current.Data).Span);
                if (reader.ReadInt32() != SqlCatalog.RecordSpaceFormatKind) { continue; }
                if (version is not null) { return null; }
                version = SqlCatalog.ReadFormatVersion(ref reader);
            }
            return version;
        }
        catch (Exception error) when (error is DatabaseTypeException or SqlCatalogException or InvalidDataException)
        {
            return null;
        }
    }
}
