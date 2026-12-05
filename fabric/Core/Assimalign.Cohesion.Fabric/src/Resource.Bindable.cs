using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

public abstract class BindableResource : IBindableResource
{
    private readonly List<IResourceBinding> _bindings = [];
    private ResourceId? _id;

    protected BindableResource()
    {
        Bindings = _bindings.AsReadOnly();
    }

    public virtual ResourceId Id
    {
        get => _id ?? new ResourceId(Name, Category);
        set => _id = value;
    }

    public abstract ResourceName Name { get; }
    public abstract ResourceCategory Category { get; }
    public ResourceProperties Properties { get; protected set; } = default!;
    public IReadOnlyList<IResourceBinding> Bindings { get; }


    IResourceProperties? IResource.Properties => Properties;

    public void Bind(IResourceBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        OnBind(binding);
        _bindings.Add(binding);
    }


    protected virtual void OnBind(IResourceBinding binding)
    {

    }
}
