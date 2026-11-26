using System.ComponentModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>Identifies a declared or referenced resource.</summary>
public interface IResource
{
    /// <summary>Gets the name of the resource.</summary>
    string Name { get; }

    /// <summary>Gets the identity used to build references to the resource.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    ResourceIdentity Identity { get; }
}
