using System.ComponentModel;

using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Represents a typed reference to a portable resource output.
/// </summary>
/// <typeparam name="T">The type of value carried by the declaration.</typeparam>
// Deviates from the repo interface-first rule per design decision: the concrete output handle supports implicit conversion to declaration values.
public sealed class Output<T> : IFabricDeclarationReference where T : notnull
{
    private readonly FabricReference _reference;
    private readonly ResourceIdentity _source;

    internal Output(FabricReference reference, ResourceIdentity source)
    {
        _reference = reference;
        _source = source;
    }

    FabricReference IFabricDeclarationReference.Reference => _reference;

    ResourceIdentity? IFabricDeclarationReference.Source => _source;

    /// <inheritdoc />
public override string ToString()
        => DeclarationTextMarker.Mark($"the output '{_reference.Path?.Split('/')[^1]}' of '{_source.Name}'");
}
