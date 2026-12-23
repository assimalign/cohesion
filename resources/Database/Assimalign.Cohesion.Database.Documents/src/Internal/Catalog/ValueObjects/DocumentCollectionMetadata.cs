using System;

namespace Assimalign.Cohesion.Database.Documents.Internal;

/// <summary>
/// Collection names are case-sensitive. A new collection gets a fresh identity even when its
/// name is reused. Only a schema-owned collection has an owning schema name.
/// </summary>
internal readonly record struct DocumentCollectionMetadata(
    Guid Id,
    string Name,
    DatabaseObjectOwner Owner = DatabaseObjectOwner.Adhoc,
    string? OwningSchema = null);

