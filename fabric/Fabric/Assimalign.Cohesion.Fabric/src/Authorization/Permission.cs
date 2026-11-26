using System.ComponentModel;

using Assimalign.Cohesion.Fabric.Internal;
using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Identifies a catalog permission that a custom role can grant.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the authoring API passes concrete catalog permissions in role definitions.
public sealed class Permission
{
    private Permission(ResourceTypeName type, string name, bool sensitive)
    {
        Name = $"{type}/{name}";
        Type = type;
        Area = RoleChecks.Area(type);
        IsSensitive = sensitive;
    }

    /// <summary>
    /// Gets the catalog name of the permission.
    /// </summary>
    public string Name { get; }

    internal ResourceTypeName Type { get; } // "Cohesion.Database/databases"

    /// <summary>
    /// Gets the area of the resource type the permission covers.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public string Area { get; }

    /// <summary>
    /// Gets whether the permission represents a sensitive action.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public bool IsSensitive { get; }

    /// <summary>
    /// Provides a base for permission groups contributed by provider packages.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public abstract class Group
    {
        /// <summary>
        /// Defines a permission for a resource type.
        /// </summary>
        /// <param name="type">The resource type that owns the permission.</param>
        /// <param name="name">The catalog path relative to the resource type.</param>
        /// <param name="sensitive">Whether the permission represents a sensitive action.</param>
        /// <returns>The permission that can be added to custom roles.</returns>
        protected static Permission Define(ResourceTypeName type, string name, bool sensitive = false)
            => new(type, name, sensitive);
    }
}
