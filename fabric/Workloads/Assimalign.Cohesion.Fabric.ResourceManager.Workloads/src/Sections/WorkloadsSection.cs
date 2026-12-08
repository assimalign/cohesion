using System;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Declares low-level workloads in the current resource scope.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the authoring API exposes a concrete section to provide its typed verbs.
public sealed class WorkloadsSection
{
    private readonly IFabricResourceCollection _scope;

    internal WorkloadsSection(IFabricResourceCollection scope)
    {
        _scope = scope;
    }

    /// <summary>
    /// Declares a workload.
    /// </summary>
    /// <typeparam name="TProject">The project the workload runs.</typeparam>
    /// <param name="name">The name of the resource.</param>
    /// <param name="declaration">The declaration of the resource.</param>
    /// <returns>The declared workload.</returns>
    /// <exception cref="ArgumentException">A declaration argument is invalid.</exception>
    /// <exception cref="FabricDeclarationException">The resource name or a shared declaration value is invalid.</exception>
    /// <exception cref="InvalidOperationException">The declaration is refused in this scope.</exception>
    [OverloadResolutionPriority(1)]
    public Workload AddWorkload<TProject>(string name, WorkloadDeclaration declaration)
        where TProject : IProgramProject<Workload>
        => Declare(name, DeclarationCallback.Object(name, declaration), ProgramProject.Of<TProject, Workload>());

    /// <summary>
    /// Declares a workload.
    /// </summary>
    /// <typeparam name="TProject">The project the workload runs.</typeparam>
    /// <param name="name">The name of the resource.</param>
    /// <param name="configure">The callback that configures the resource before it is declared.</param>
    /// <returns>The declared workload.</returns>
    /// <exception cref="ArgumentException">A declaration argument is invalid.</exception>
    /// <exception cref="FabricDeclarationException">The resource name or a shared declaration value is invalid.</exception>
    /// <exception cref="InvalidOperationException">The declaration is refused in this scope.</exception>
    public Workload AddWorkload<TProject>(string name, Action<WorkloadDeclaration>? configure = null)
        where TProject : IProgramProject<Workload>
        => Declare(name, DeclarationCallback.Run(name, new(), configure), ProgramProject.Of<TProject, Workload>());

    /// <summary>
    /// Declares a workload.
    /// </summary>
    /// <param name="name">The name of the resource.</param>
    /// <param name="declaration">The declaration of the resource.</param>
    /// <returns>The declared workload.</returns>
    /// <exception cref="ArgumentException">A declaration argument is invalid.</exception>
    /// <exception cref="FabricDeclarationException">The resource name or a shared declaration value is invalid.</exception>
    /// <exception cref="InvalidOperationException">The declaration is refused in this scope.</exception>
    [OverloadResolutionPriority(1)]
    public Workload AddWorkload(string name, WorkloadDeclaration declaration)
        => Declare(name, DeclarationCallback.Object(name, declaration), project: null);

    /// <summary>
    /// Declares a workload.
    /// </summary>
    /// <param name="name">The name of the resource.</param>
    /// <param name="image">The image the workload runs.</param>
    /// <param name="configure">The callback that configures the resource before it is declared.</param>
    /// <returns>The declared workload.</returns>
    /// <exception cref="ArgumentException">A declaration argument is invalid.</exception>
    /// <exception cref="FabricDeclarationException">The resource name or a shared declaration value is invalid.</exception>
    /// <exception cref="InvalidOperationException">The declaration is refused in this scope.</exception>
    public Workload AddWorkload(string name, string image, Action<WorkloadDeclaration>? configure = null)
        => Declare(name, DeclarationCallback.Run(name, new() { Image = image }, configure), project: null);

    private Workload Declare(string name, WorkloadDeclaration declaration, ProgramProject? project)
    {
        if (project is not null)
        {
            ((IProgramDeclaration)declaration).RunsProject(project);
        }
        return new(_scope.Declare(Workload.Type, name, declaration, Workload.Descriptor));
    }
}
