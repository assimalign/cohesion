using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Declares resources that run a program from a project selected by the AppHost.
/// </summary>
/// <typeparam name="TResource">The resource type returned by the section or produced by the project.</typeparam>
/// <typeparam name="TDeclaration">The declaration type accepted by the section.</typeparam>
// Deviates from the repo interface-first rule per design decision: the authoring API exposes a concrete section to provide its typed verbs.
public sealed class ProgramSection<TResource, TDeclaration>
    where TResource : PhysicalResource
    where TDeclaration : ResourceDeclaration, IProjectDeclaration, new()
{
    private readonly IResourceScope _scope;
    private readonly ResourceTypeName _type;
    private readonly Predefined? _predefined;
    private readonly Func<ResourceIdentity, TResource> _create;

    /// <summary>
    /// Creates a section that registers project-backed resources.
    /// </summary>
    /// <param name="scope">The scope in which the resource is declared.</param>
    /// <param name="type">The resource type identifier.</param>
    /// <param name="predefined">The defaults provided by the resource type, when available.</param>
    /// <param name="create">The factory that constructs the resource handle.</param>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public ProgramSection(
        IResourceScope scope,
        ResourceTypeName type,
        Predefined? predefined,
        Func<ResourceIdentity, TResource> create)
    {
        this._scope = scope;
        this._type = type;
        this._predefined = predefined;
        this._create = create;
    }

    /// <summary>
    /// Declares a resource backed by the selected project.
    /// </summary>
    /// <typeparam name="TProject">The project type that identifies the program to run.</typeparam>
    /// <param name="name">The name to use.</param>
    /// <param name="declaration">The declaration to apply.</param>
    /// <returns>The declared resource handle.</returns>
    /// <exception cref="ArgumentException">The declaration input is invalid or the callback is async.</exception>
    /// <exception cref="InvalidOperationException">The declaration conflicts with the application or another declaration.</exception>
    [OverloadResolutionPriority(1)]
    public TResource Add<TProject>(string name, TDeclaration declaration)
        where TProject : IProject<TResource>
        => Declare<TProject>(name, Callback.Object(name, declaration));

    /// <summary>
    /// Declares a resource backed by the selected project configured by an optional callback.
    /// </summary>
    /// <typeparam name="TProject">The project type that identifies the program to run.</typeparam>
    /// <param name="name">The name to use.</param>
    /// <param name="configure">The optional synchronous callback that configures the declaration.</param>
    /// <returns>The declared resource handle.</returns>
    /// <exception cref="ArgumentException">The declaration input is invalid or the callback is async.</exception>
    /// <exception cref="InvalidOperationException">The declaration conflicts with the application or another declaration.</exception>
    public TResource Add<TProject>(string name, Action<TDeclaration>? configure = null)
        where TProject : IProject<TResource>
        => Declare<TProject>(name, Callback.Run(name, new TDeclaration(), configure));

    private TResource Declare<TProject>(string name, TDeclaration declaration)
        where TProject : IProject<TResource>
    {
        declaration.RunsProject(ProgramProject.Of<TProject, TResource>());
        return _create(_scope.Declare(_type, name, declaration, _predefined));
    }
}
