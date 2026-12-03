using System;

using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>Provides typed resource references for an external application.</summary>
public interface IExternalApplicationResourceCollection
{
    /// <summary>Records a reference to a named resource in the external application.</summary>
    /// <param name="type">The resource type identifier.</param>
    /// <param name="name">The name of the resource.</param>
    /// <returns>The identity of the referenced resource.</returns>
    /// <exception cref="FabricDeclarationException">The resource name is invalid.</exception>
    ResourceIdentity Reference(ResourceTypeName type, string name);

    /// <summary>Creates a section that resolves references of one resource type.</summary>
    /// <typeparam name="TResource">The resource handle type.</typeparam>
    /// <param name="type">The resource type identifier.</param>
    /// <param name="create">The factory that constructs the resource handle.</param>
    /// <returns>The section for the external application.</returns>
    ExternalResourceSection<TResource> CreateExternalResourceSection<TResource>(
        ResourceTypeName type, Func<ResourceIdentity, TResource> create)
        where TResource : Resource;
}
