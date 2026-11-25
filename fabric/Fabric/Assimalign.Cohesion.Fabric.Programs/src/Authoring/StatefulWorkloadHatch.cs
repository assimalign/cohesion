namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Configures the hatch of a stateful workload.
/// </summary>
// Deviates from the repo interface-first rule per design decision: an AppHost writes new() { ... }, so the declaration is a public concrete class.
public sealed class StatefulWorkloadHatch : WorkloadHatchBase
{
}
