using System;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Fabric.Storage.ResourceModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Declares volumes in the application model.
/// </summary>
public sealed class StorageSection
{
    private readonly IResourceModelBuilder _model;

    internal StorageSection(IResourceModelBuilder model)
    {
        ArgumentNullException.ThrowIfNull(model);
        _model = model;
    }

    /// <summary>
    /// Registers the desired state for a volume.
    /// </summary>
    [OverloadResolutionPriority(1)]
    public IResourceModelBuilder AddVolume(ResourceName name, VolumeDeclaration declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        return _model.AddResource(new VolumeResource(name, declaration.ToSpec()));
    }

    /// <summary>
    /// Queues a volume declaration with an optional configuration callback.
    /// </summary>
    public IResourceModelBuilder AddVolume(ResourceName name, VolumeSize size, Action<VolumeDeclaration>? configure = null)
    {
        return _model.AddResource(_ =>
        {
            var declaration = new VolumeDeclaration { Size = size };
            configure?.Invoke(declaration);
            return new VolumeResource(name, declaration.ToSpec());
        });
    }

    /// <summary>
    /// Queues a callback that creates a volume with access to the model context.
    /// </summary>
    public IResourceModelBuilder AddVolume(Func<IResourceModelContext, VolumeResource> configure)
        => _model.AddResource(configure);
}
