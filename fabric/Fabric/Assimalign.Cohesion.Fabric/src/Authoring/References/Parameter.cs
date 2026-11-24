using System.ComponentModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Identifies an environment parameter whose value is resolved at admission.
/// </summary>
public sealed class Parameter
{
    internal Parameter(string name)
    {
        Name = name;
    }

    /// <summary>
    /// Gets the environment parameter name.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the structural reference to the parameter.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public FabricRef Ref => new("Cohesion.Environments/parameters", ResourceName.FromEnvironmentValue(Name));

    /// <inheritdoc />
public override string ToString() => Declared.Mark($"the parameter '{Name}'");
}
