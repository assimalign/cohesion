namespace Assimalign.Cohesion.Database.Blob.Protocol;

/// <summary>
/// The name and ownership of a container visible in a Blob database snapshot.
/// </summary>
public sealed class BlobContainerProperties
{
    /// <summary>
    /// Gets the ordinal, case-sensitive name of the container within its database.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>
    /// Gets the owner using the catalog spelling <c>Adhoc</c> or <c>Schema</c>.
    /// </summary>
    public required string Owner { get; init; }

    /// <summary>
    /// Gets the owning schema name, or null for an ad hoc container.
    /// </summary>
    public string? OwningSchema { get; init; }
}
