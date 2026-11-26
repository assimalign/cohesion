using System.ComponentModel;

using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Identifies an environment parameter whose value is resolved at admission.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the concrete parameter handle supports implicit conversion to declaration values.
public sealed class Parameter
{
    private readonly ResourceName _name;

    internal Parameter(ResourceName name)
    {
        _name = name;
    }

    /// <summary>
    /// Gets the environment parameter name.
    /// </summary>
    public string Name => _name.Value;

    /// <summary>
    /// Gets the structural reference to the parameter.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public FabricRef Ref => new("Cohesion.Environments/parameters", _name);

    /// <inheritdoc />
public override string ToString() => FabricDeclarationException.MarkReference($"the parameter '{Name}'");
}
