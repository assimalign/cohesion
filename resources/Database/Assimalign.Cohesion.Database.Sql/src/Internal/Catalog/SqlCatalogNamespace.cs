using System;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A persisted SQL namespace with its declaration owner.
/// </summary>
internal sealed class SqlCatalogNamespace
{
    // Preserve spelling and compare names without case.
    public SqlCatalogNamespace(string name, DatabaseObjectOwner owner = DatabaseObjectOwner.Adhoc, string? owningSchema = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        SqlCatalogOwnership.Validate(owner, owningSchema);
        Name = name;
        Owner = owner;
        OwningSchema = owningSchema;
    }

    public string Name { get; }

    public DatabaseObjectOwner Owner { get; }

    public string? OwningSchema { get; }
}
