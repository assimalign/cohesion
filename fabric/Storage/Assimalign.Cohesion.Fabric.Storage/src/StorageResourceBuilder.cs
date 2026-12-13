using System;

namespace Assimalign.Cohesion.Fabric.Storage.ResourceModel;

/// <summary>
/// Registers volumes to configure during model build.
/// </summary>
/// <remarks>
/// The section sets what the caller supplies and nothing else. The rules on a volume's own properties run when its
/// resource is validated.
/// </remarks>
public sealed class StorageResourceBuilder
{
    private readonly ResourceModelBuilder _builder;

    internal StorageResourceBuilder(ResourceModelBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        _builder = builder;
    }

    /// <summary>
    /// Adds a volume of the supplied size.
    /// </summary>
    /// <param name="name">The volume name.</param>
    /// <param name="size">The capacity: a <see cref="VolumeSize"/>, or a string such as <c>10Gi</c>.</param>
    /// <param name="configure">Sets the remaining properties when the model builds.</param>
    /// <returns>The builder.</returns>
    public ResourceModelBuilder AddVolume(ResourceName name, VolumeSize size,
        Action<ResourceModelContext, VolumeResource>? configure = null)
    {
        return _builder.AddResource(context =>
        {
            var volume = new VolumeResource(name);
            volume.Properties!.CapacityBytes = size.Bytes;
            configure?.Invoke(context, volume);
            return volume;
        });
    }

    /// <summary>
    /// Adds a volume created from the model context.
    /// </summary>
    /// <param name="configure">Creates the volume when the model builds.</param>
    /// <returns>The builder.</returns>
    public ResourceModelBuilder AddVolume(Func<ResourceModelContext, VolumeResource> configure)
    {
        return _builder.AddResource(configure);
    }
}
