namespace Assimalign.Cohesion.Fabric.Workloads;

/// <summary>
/// Represents the desired state of a workload.
/// </summary>
public interface IWorkloadResource : IResource
{
    /// <summary>
    /// Gets the program or image to run.
    /// </summary>
    WorkloadSource Source { get; }

    /// <summary>
    /// Gets the workload settings.
    /// </summary>
    WorkloadSpec Spec { get; }
}
