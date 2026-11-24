using System.ComponentModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Identifies an environment secret that can be assigned to a setting.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the concrete secret handle supports implicit conversion to setting values.
public sealed class Secret
{
    internal Secret(string name)
    {
        Name = name;
    }

    /// <summary>
    /// Gets the environment secret name.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the structural reference to the secret.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public FabricRef Ref => new("Cohesion.Environments/secrets", ResourceName.FromEnvironmentValue(Name));

    /// <inheritdoc />
public override string ToString() => Declared.Mark($"the secret '{Name}'");
}
