using System.ComponentModel;

using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Identifies an environment secret that can be assigned to a setting.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the concrete secret handle supports implicit conversion to setting values.
public sealed class Secret
{
    private readonly ResourceName _name;

    internal Secret(ResourceName name)
    {
        _name = name;
    }

    /// <summary>
    /// Gets the environment secret name.
    /// </summary>
    public string Name => _name.Value;

    /// <summary>
    /// Gets the structural reference to the secret.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public FabricRef Ref => new("Cohesion.Environments/secrets", _name);

    /// <inheritdoc />
public override string ToString() => FabricDeclarationException.MarkReference($"the secret '{Name}'");
}
