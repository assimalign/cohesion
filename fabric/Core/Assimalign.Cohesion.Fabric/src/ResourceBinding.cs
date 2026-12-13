using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Links two resources and specifies their relative deployment order.
/// </summary>
public sealed class ResourceBinding
{
    private readonly Resource? _authoredTarget;
    private readonly Action<ResourceModelContext, ResourceBinding>? _configure;

    /// <summary>
    /// References a resource by ID. A complete model resolves the target after its resources are available.
    /// </summary>
    public ResourceBinding(ResourceId reference, ResourceBindingOrder order = ResourceBindingOrder.ReferenceFirst)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference.Value, nameof(reference));
        Reference = reference;
        Order = ArgumentException.ThrowIfEnumNotDefined(order);
    }

    /// <summary>
    /// Contributes an authored target and an optional callback that runs during each model build.
    /// </summary>
    public ResourceBinding(Resource target, ResourceBindingOrder order = ResourceBindingOrder.ReferenceFirst,
        Action<ResourceModelContext, ResourceBinding>? configure = null)
        : this((target ?? throw new ArgumentNullException(nameof(target))).Id, order)
    {
        _authoredTarget = target;
        Target = target;
        _configure = configure;
    }

    /// <summary>
    /// Gets the target ID carried in the manifest.
    /// </summary>
    public ResourceId Reference { get; }

    /// <summary>
    /// Gets the target instance in the local model once it has been supplied or resolved.
    /// </summary>
    public Resource? Target { get; private set; }

    /// <summary>
    /// Gets the deployment order of the owner and target.
    /// </summary>
    public ResourceBindingOrder Order { get; }

    internal void Configure(ResourceModelContext context)
    {
        if (_authoredTarget is { } target)
        {
            context.AddResource(target);
        }
        _configure?.Invoke(context, this);
    }

    internal void Resolve(Resource target)
    {
        if (target.Id != Reference)
        {
            throw new ArgumentException(nameof(target));
        }
        Target = target;
    }
}
