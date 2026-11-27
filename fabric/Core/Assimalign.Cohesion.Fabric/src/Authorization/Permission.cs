
using Assimalign.Cohesion.Fabric.Internal;
using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Identifies a catalog permission that a custom role can grant.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the authoring API passes concrete catalog permissions in role definitions.
public sealed class Permission
{
    private Permission(ResourceTypeName type, string name, bool isSensitive)
    {
        Name = $"{type}/{name}";
        Type = type;
        Area = RoleChecks.Area(type);
        IsSensitive = isSensitive;
    }

    /// <summary>
    /// Gets the catalog name of the permission.
    /// </summary>
    public string Name { get; }

    internal ResourceTypeName Type { get; } // "Cohesion.Database/databases"

    /// <summary>
    /// Gets the area of the resource type the permission covers.
    /// </summary>
    internal string Area { get; }

    /// <summary>
    /// Gets whether the permission represents a sensitive action.
    /// </summary>
    internal bool IsSensitive { get; }

    /// <summary>
    /// Creates a catalog permission for a resource type.
    /// </summary>
    /// <param name="type">The resource type that owns the permission.</param>
    /// <param name="name">The catalog path relative to the resource type.</param>
    /// <param name="isSensitive">Whether the permission represents a sensitive action.</param>
    /// <returns>The permission that can be added to custom roles.</returns>
    public static Permission Create(ResourceTypeName type, string name, bool isSensitive = false)
        => new(type, name, isSensitive);
}
