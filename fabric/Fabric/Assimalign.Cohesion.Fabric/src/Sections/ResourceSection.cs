using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Declares resources whose provider supplies their implementation.
/// </summary>
/// <typeparam name="TResource">The resource type returned by the section or produced by the project.</typeparam>
/// <typeparam name="TDeclaration">The declaration type accepted by the section.</typeparam>
// Deviates from the repo interface-first rule per design decision: the authoring API exposes a concrete section to provide its typed verbs.
public sealed class ResourceSection<TResource, TDeclaration>
    where TResource : Resource
    where TDeclaration : ResourceDeclaration, new()
{
    private readonly IFabricApplicationResourceCollection _scope;
    private readonly ResourceTypeName _type;
    private readonly IResourceDeclarationInitializer? _defaults;
    private readonly Func<ResourceIdentity, TResource> _create;

    /// <summary>
    /// Creates a section that registers provider-backed resources.
    /// </summary>
    /// <param name="scope">The scope in which the resource is declared.</param>
    /// <param name="type">The resource type identifier.</param>
    /// <param name="defaults">The defaults provided by the resource type, when available.</param>
    /// <param name="create">The factory that constructs the resource handle.</param>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public ResourceSection(
        IFabricApplicationResourceCollection scope,
        ResourceTypeName type,
        IResourceDeclarationInitializer? defaults,
        Func<ResourceIdentity, TResource> create)
    {
        this._scope = scope;
        this._type = type;
        this._defaults = defaults;
        this._create = create;
    }

    /// <summary>
    /// Declares a resource backed by the provider.
    /// </summary>
    /// <param name="name">The name to use.</param>
    /// <param name="declaration">The declaration to apply.</param>
    /// <returns>The declared resource handle.</returns>
    /// <exception cref="ArgumentException">The declaration input is invalid or the callback is async.</exception>
    /// <exception cref="InvalidOperationException">The declaration conflicts with the application or another declaration.</exception>
    [OverloadResolutionPriority(1)]
    public TResource Add(string name, TDeclaration declaration)
        => _create(_scope.Declare(_type, name, DeclarationCallback.Object(name, declaration), _defaults));

    /// <summary>
    /// Declares a resource backed by the provider configured by an optional callback.
    /// </summary>
    /// <param name="name">The name to use.</param>
    /// <param name="configure">The optional synchronous callback that configures the declaration.</param>
    /// <returns>The declared resource handle.</returns>
    /// <exception cref="ArgumentException">The declaration input is invalid or the callback is async.</exception>
    /// <exception cref="InvalidOperationException">The declaration conflicts with the application or another declaration.</exception>
    public TResource Add(string name, Action<TDeclaration>? configure = null)
        => _create(_scope.Declare(_type, name, DeclarationCallback.Run(name, new TDeclaration(), configure), _defaults));
}
