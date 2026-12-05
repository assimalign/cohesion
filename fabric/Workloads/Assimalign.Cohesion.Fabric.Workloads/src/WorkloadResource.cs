using System;

namespace Assimalign.Cohesion.Fabric.Workloads;

/// <summary>
/// Describes an image-backed workload.
/// </summary>
public sealed class WorkloadResource : Resource, IWorkloadResource
{
    /// <inheritdoc />
    public override ResourceName Name { get; }

    /// <inheritdoc />
    public override ResourceCategory Category { get; }

    /// <summary>
    /// Creates a workload that runs an image.
    /// </summary>
    public WorkloadResource(ResourceName name, string image)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        Name = name;
        Category = WorkloadResourceTypes.Workloads;
        Source = WorkloadSource.FromImage(image);
    }

    /// <inheritdoc />
    public WorkloadSource Source { get; }

    /// <inheritdoc />
    public WorkloadSpec Spec { get; set; } = new();
}
