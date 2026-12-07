using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.Workloads;

/// <summary>
/// Desired settings shared by image and project workloads.
/// </summary>
public sealed record WorkloadSpec
{
    /// <summary>
    /// Gets how many instances run.
    /// </summary>
    public int Replicas { get; init; } = 1;

    /// <summary>
    /// Gets the ports the workload listens on.
    /// </summary>
    public IReadOnlyList<WorkloadPort> Ports { get; init; } = [];

    /// <summary>
    /// Gets the configuration the workload receives, by configuration key. A value is a literal or
    /// a reference to another resource's output.
    /// </summary>
    public IReadOnlyDictionary<string, ResourceValue<string>> Settings { get; init; } = new Dictionary<string, ResourceValue<string>>();

    /// <summary>
    /// Gets a value indicating whether each instance keeps a stable identity and storage across restarts.
    /// </summary>
    public bool Stateful { get; init; }

    /// <summary>
    /// Gets a value indicating whether the workload runs to completion once instead of staying up.
    /// </summary>
    public bool OneShot { get; init; }

    /// <summary>
    /// Gets the volumes the workload mounts, if any.
    /// </summary>
    public IReadOnlyList<WorkloadMount> Mounts { get; init; } = [];

    /// <summary>
    /// Gets the readiness probe, if any.
    /// </summary>
    public WorkloadProbe? Readiness { get; init; }

    /// <summary>
    /// Gets the ID of the identity the workload runs as, if any.
    /// </summary>
    public ResourceId? Identity { get; init; }
}
