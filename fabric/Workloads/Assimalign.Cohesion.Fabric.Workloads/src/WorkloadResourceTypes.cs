namespace Assimalign.Cohesion.Fabric.Workloads;

/// <summary>
/// The resource types the Workloads area serves.
/// </summary>
public static class WorkloadResourceTypes
{
    /// <summary>
    /// <c>cohesion.workloads/workload</c>: something to run.
    /// </summary>
    public static ResourceCategory Workloads { get; } = new("cohesion.workloads", "workload");
}
