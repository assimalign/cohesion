using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.ResourceModel;

/// <summary>
/// The resource types and actions one provider serves. The ResourceManager's catalog is the union
/// of its providers' manifests, closed per build.
/// </summary>
/// <param name="Types">The resource types.</param>
/// <param name="Actions">The actions on those types.</param>
public sealed record ResourceProviderManifest
{
    public ResourceProviderManifest(
        IReadOnlyList<ResourceTypeManifest> types, 
        IReadOnlyList<ResourceActionManifest> actions)
    {
        Types = types;
        Actions = actions;
    }

    /// <summary>
    /// 
    /// </summary>
    public IReadOnlyList<ResourceTypeManifest> Types { get; }

    /// <summary>
    /// 
    /// </summary>
    public IReadOnlyList<ResourceActionManifest> Actions { get; }
}
