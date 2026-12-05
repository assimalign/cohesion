using System;

namespace Assimalign.Cohesion.Fabric.Workloads;

/// <summary>
/// Describes a workload backed by a program project.
/// </summary>
public sealed class ProgramWorkloadResource : ProgramResource<ProgramWorkloadResourceProperties>, IWorkloadResource
{
    /// <summary>
    /// Creates a workload that runs the program built from a project.
    /// </summary>
    /// <param name="name">The workload name.</param>
    /// <param name="projectPath">The path to the program project.</param>
    /// <param name="assemblyName">The program assembly name, when known.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> or <paramref name="projectPath"/> is empty or whitespace.</exception>
    public ProgramWorkloadResource(ResourceName name, string projectPath, string? assemblyName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        Name = name;
        Category = WorkloadResourceTypes.Workloads;
        Properties = new ProgramWorkloadResourceProperties
        {
            Program = new ProgramInfo { ProjectPath = projectPath, AssemblyName = assemblyName },
        };
    }

    /// <inheritdoc />
    public override ResourceName Name { get; }

    /// <inheritdoc />
    public override ResourceCategory Category { get; }

    /// <summary>
    /// Gets or sets the program's named tier.
    /// </summary>
    public string? Tier { get; set; }

    /// <inheritdoc />
    public WorkloadSource Source
    {
        get
        {
            var program = Properties.Program.AssemblyName ?? Properties.Program.ProjectPath!;
            return Tier is null ? WorkloadSource.FromProgram(program) : WorkloadSource.FromProgram(program, Tier);
        }
    }

    /// <inheritdoc />
    public WorkloadSpec Spec { get; set; } = new();
}
