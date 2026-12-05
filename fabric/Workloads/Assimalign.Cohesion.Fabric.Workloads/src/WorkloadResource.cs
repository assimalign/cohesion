namespace Assimalign.Cohesion.Fabric.Workloads;

/// <summary>
/// Describes an image-backed workload.
/// </summary>
public sealed class WorkloadResource : Resource, IWorkloadResource
{
    /// <summary>
    /// Creates a workload that runs an image.
    /// </summary>
    public WorkloadResource(ResourceName name, string image) : base(name, WorkloadResourceTypes.Workloads)
    {
        Source = WorkloadSource.FromImage(image);
    }

    /// <inheritdoc />
    public WorkloadSource Source { get; }

    /// <inheritdoc />
    public WorkloadSpec Spec { get; set; } = new();
}
