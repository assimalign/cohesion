using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides identity and binding registration for a typed resource.
/// </summary>
public abstract class Resource : IResource
{
    private ResourceId? _id;

    protected Resource()
    {

    }

    public virtual ResourceId Id
    {
        get => _id ?? new ResourceId(Name, Category);
        set => _id = value;
    }

    public abstract ResourceName Name { get; }
    public abstract ResourceCategory Category { get; }
    public ResourceProperties Properties { get; protected set; } = default!;

    IResourceProperties? IResource.Properties => Properties;

}