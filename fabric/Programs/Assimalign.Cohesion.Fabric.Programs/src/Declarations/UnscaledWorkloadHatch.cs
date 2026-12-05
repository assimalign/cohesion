namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Configures the hatch of a workload that takes an instance count instead of scale.
/// </summary>
// Deviates from the repo interface-first rule per design decision: an AppHost writes new() { ... }, so the declaration is a public concrete class.
public sealed class UnscaledWorkloadHatch : ProgramHatch
{
    private int? _instances;

    /// <summary>
    /// Sets the number of instances of the workload.
    /// </summary>
    public int Instances { init => _instances = value; }

    internal override int? DeclaredInstances => _instances;
}
