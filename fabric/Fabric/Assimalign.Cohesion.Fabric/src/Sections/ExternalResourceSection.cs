using System;
using System.ComponentModel;

using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Creates references to resources owned by another application.
/// </summary>
/// <typeparam name="TResource">The resource type returned by the section or produced by the project.</typeparam>
// Deviates from the repo interface-first rule per design decision: the authoring API exposes a concrete section to provide its typed verbs.
public sealed class ExternalResourceSection<TResource> where TResource : Resource
{
    private readonly ExternalApplication _application;
    private readonly ResourceTypeName _type;
    private readonly Func<ResourceIdentity, TResource> _create;

    /// <summary>
    /// Creates a section that resolves references of one resource type.
    /// </summary>
    /// <param name="application">The application that owns the referenced resource.</param>
    /// <param name="type">The resource type identifier.</param>
    /// <param name="create">The factory that constructs the resource handle.</param>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public ExternalResourceSection(
        ExternalApplication application, ResourceTypeName type, Func<ResourceIdentity, TResource> create)
    {
        this._application = application;
        this._type = type;
        this._create = create;
    }

    /// <summary>
    /// Creates a reference to a named resource in the other application.
    /// </summary>
    /// <param name="name">The name to use.</param>
    /// <returns>The referenced resource handle.</returns>
    /// <exception cref="FabricDeclarationException">The name is invalid.</exception>
    public TResource Get(string name) => _create(_application.Reference(_type, name));
}
