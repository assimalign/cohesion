namespace Assimalign.Cohesion.Fabric.Workloads;

/// <summary>
/// Describes a workload backed by a program project.
/// </summary>
public sealed class ProgramWorkloadResource : ProgramResource, IWorkloadResource
{
    /// <summary>
    /// Creates a workload that runs the program built from a project.
    /// </summary>
    public ProgramWorkloadResource(ResourceName name, string projectPath, string? assemblyName = null)
        : base(name, WorkloadResourceTypes.Workloads, projectPath, assemblyName)
    {
    }

    /// <summary>
    /// Gets or sets the program's named tier.
    /// </summary>
    public string? Tier { get; set; }

    /// <inheritdoc />
    public WorkloadSource Source => Tier is null
        ? WorkloadSource.FromProgram(AssemblyName ?? ProjectPath)
        : WorkloadSource.FromProgram(AssemblyName ?? ProjectPath, Tier);

    /// <inheritdoc />
    public WorkloadSpec Spec { get; set; } = new();
}
