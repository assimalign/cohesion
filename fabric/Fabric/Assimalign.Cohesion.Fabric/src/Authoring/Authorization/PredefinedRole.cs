using System.Collections.Generic;
using System.ComponentModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Identifies a role supplied by the ResourceManager or a provider.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the authoring API uses a distinct predefined role as the base of a custom role.
public sealed class PredefinedRole : Role
{
    private PredefinedRole(string name, string? area) : base(name)
    {
        Area = area;
    }

    /// <summary>
    /// Gets the area the role applies to, if limited to one area.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public string? Area { get; }

    internal override IReadOnlyList<string> Areas => Area is null ? [] : [Area];

    /// <summary>
    /// Provides a base for predefined role groups contributed by provider packages.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public abstract class Group
    {
        private readonly string? _area;

        /// <summary>
        /// Initializes a group for one provider area or for ResourceManager roles.
        /// </summary>
        /// <param name="area">The provider area, or null for ResourceManager roles.</param>
        protected Group(string? area)
        {
            this._area = area;
        }

        /// <summary>
        /// Defines a predefined role in this group’s scope.
        /// </summary>
        /// <param name="name">The role name within the group.</param>
        /// <returns>The predefined role.</returns>
        protected PredefinedRole Define(string name) => new(_area is null ? name : $"{_area} {name}", _area);
    }
}
