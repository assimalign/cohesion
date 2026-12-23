using System;
using System.IO;
using System.Linq;
using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Types;

using Assimalign.Cohesion.Database.Sql.Catalog;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal static class SqlCatalogCreation
{
    internal const int CounterRecordKind = 2;
    internal const int CollationRecordKind = 7;
    internal const int NamespaceRecordKind = 15;

    // Only creation's counter, optional collation and dbo may precede the final marker.
    internal static bool IsCreationOnly(SqlStorage storage, SqlCatalog catalog, string defaultNamespace)
    {
        if (catalog.RecordSpaceFormatVersion != 0 || catalog.Namespaces.Any(schema => schema.Name != defaultNamespace || schema.Owner != DatabaseObjectOwner.Adhoc || schema.OwningSchema is not null)) { return false; }
        using var iterator = storage.GetUnitIterator(SqlStorage.CatalogOwner);
        while (iterator.MoveNext())
        {
            ReadOnlyMemory<byte> payload;
            try { payload = SqlStorage.CatalogPayload(iterator.Current.Data); }
            catch (InvalidDataException) { return false; }
            var reader = new DatabaseKeyReader(payload.Span);
            int kind = reader.ReadInt32();
            if (kind == CounterRecordKind)
            {
                if (reader.ReadInt64() != 1) { return false; }
                long generation = reader.ReadInt64();
                // Collation retries can durably advance this counter before the final marker.
                if (generation < 0 || !reader.IsAtEnd) { return false; }
            }
            else if (kind is not (CollationRecordKind or NamespaceRecordKind)) { return false; }
        }
        return true;
    }
}
