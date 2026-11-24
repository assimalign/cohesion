namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Configures the hatch of a workload that takes an instance count instead of scale.
/// </summary>
public sealed class UnscaledWorkloadHatch : WorkloadHatchBase
{
    private int? _instances;

    /// <summary>Sets the number of instances of the workload.</summary>
    public int Instances { init => _instances = value; }

    internal override int? DeclaredInstances => _instances;
}
