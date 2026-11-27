using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>Gives providers the structural reference recorded in a declaration.</summary>
public interface IDeclaredReference
{
    /// <summary>Gets the structural reference.</summary>
    FabricRef Ref { get; }

    /// <summary>Gets the resource that produces the referenced output, when applicable.</summary>
    ResourceIdentity? Source { get; }
}
