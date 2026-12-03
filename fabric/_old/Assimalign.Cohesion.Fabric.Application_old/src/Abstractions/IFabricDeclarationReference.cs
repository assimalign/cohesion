using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>Gives providers the structural reference recorded in a declaration.</summary>
public interface IFabricDeclarationReference
{
    /// <summary>Gets the structural reference.</summary>
    FabricReference Reference { get; }

    /// <summary>Gets the resource that produces the referenced output, when applicable.</summary>
    ResourceIdentity? Source { get; }
}
