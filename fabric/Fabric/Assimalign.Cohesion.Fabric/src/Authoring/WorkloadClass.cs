namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Selects a placement class from the environment.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the authoring contract uses a concrete record for this value.
public sealed record WorkloadClass
{
    private WorkloadClass(string name)
    {
        Name = name;
    }

    /// <summary>
    /// Gets the environment’s name for the placement class.
    /// </summary>
    public string Name { get; }
    /// <summary>
    /// Gets the placement class for stateless programs.
    /// </summary>
    public static WorkloadClass Stateless { get; } = new("stateless");
    /// <summary>
    /// Gets the placement class for programs that keep state.
    /// </summary>
    public static WorkloadClass Stateful { get; } = new("stateful");
    /// <summary>
    /// Gets the placement class for edge programs.
    /// </summary>
    public static WorkloadClass Edge { get; } = new("edge");
    /// <inheritdoc />
public override string ToString() => Name;
}
