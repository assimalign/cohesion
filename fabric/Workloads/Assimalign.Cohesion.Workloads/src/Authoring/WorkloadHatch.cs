namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Configures the hatch of a stateless or edge workload with scale.
/// </summary>
// Deviates from the repo interface-first rule per design decision: an AppHost writes new() { ... }, so the declaration is a public concrete class.
public sealed class WorkloadHatch : WorkloadHatchBase
{
}
