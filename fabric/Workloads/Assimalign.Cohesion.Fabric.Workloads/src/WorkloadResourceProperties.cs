using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.Workloads;

/// <summary>
/// The desired state of a workload: where its code comes from and how it runs.
/// </summary>
/// <remarks>
/// A workload names either an <see cref="Image"/> or a <see cref="Program"/>. The rules on these properties run when
/// the <see cref="WorkloadResourceDefinition"/> is validated, not when they are set.
/// </remarks>
public sealed class WorkloadResourceProperties : ResourceProperties
{
    /// <summary>
    /// Gets or sets the container image the workload runs, or <see langword="null"/> when it runs a program.
    /// </summary>
    public string? Image { get; set; }

    /// <summary>
    /// Gets or sets the program the workload runs, or <see langword="null"/> when it runs an image.
    /// </summary>
    public ProgramInfo? Program { get; set; }

    /// <summary>
    /// Gets or sets the tier of a program workload, or <see langword="null"/> for the default tier.
    /// </summary>
    public string? Tier { get; set; }

    /// <summary>
    /// Gets or sets the number of replicas to run. The default is one.
    /// </summary>
    public int Replicas { get; set; } = 1;

    /// <summary>
    /// Gets the ports the workload listens on.
    /// </summary>
    public IList<WorkloadPort> Ports { get; } = new List<WorkloadPort>();

    /// <summary>
    /// Gets the settings passed to the workload, keyed by name with ordinal comparison.
    /// </summary>
    public IDictionary<string, ResourceValue<string>> Settings { get; } = new Dictionary<string, ResourceValue<string>>(StringComparer.Ordinal);

    /// <summary>
    /// Gets or sets a value indicating whether the workload keeps state and can mount volumes.
    /// </summary>
    public bool Stateful { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the workload runs once to completion.
    /// </summary>
    public bool OneShot { get; set; }

    /// <summary>
    /// Gets the volumes the workload mounts.
    /// </summary>
    public IList<WorkloadMount> Mounts { get; } = new List<WorkloadMount>();

    /// <summary>
    /// Gets or sets the probe that reports when the workload is ready, or <see langword="null"/> for none.
    /// </summary>
    public WorkloadProbe? Readiness { get; set; }

    /// <summary>
    /// Gets or sets the ID of the identity the workload runs as, or <see langword="null"/> for none.
    /// </summary>
    public ResourceId? Identity { get; set; }
}
