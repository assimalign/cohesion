using System;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.Storage.ResourceModel.Internal;

namespace Assimalign.Cohesion.Fabric.Storage.ResourceModel;

/// <summary>
/// Represents a volume that workloads can mount.
/// </summary>
/// <remarks>
/// A resource model document describes the volume with <c>capacityBytes</c>, <c>accessMode</c>, and <c>reclaim</c>.
/// The capacity is required. Access mode and reclaim policy use their defaults when omitted and travel by name.
/// </remarks>
public sealed class VolumeResource : Resource<VolumeResourceProperties>
{
    /// <summary>
    /// Creates a volume with default properties.
    /// </summary>
    /// <param name="name">The volume name.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
    public VolumeResource(ResourceName name)
        : base(name, ResourceCategory.StorageVolume, new VolumeResourceProperties())
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    public override ValueTask ValidateAsync(ResourceValidationContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var properties = Properties!;
        if (properties.CapacityBytes <= 0)
        {
            context.AddDiagnostic(new ResourceDiagnostic(ResourceDiagnosticSeverity.Error, "StorageVolumeCapacityInvalid",
                StorageErrorMessages.VolumeCapacityInvalid, "capacityBytes"));
        }
        if (!Enum.IsDefined(properties.AccessMode))
        {
            context.AddDiagnostic(new ResourceDiagnostic(ResourceDiagnosticSeverity.Error, "StorageVolumeAccessModeInvalid",
                StorageErrorMessages.VolumeAccessModeInvalid, "accessMode"));
        }
        if (!Enum.IsDefined(properties.Reclaim))
        {
            context.AddDiagnostic(new ResourceDiagnostic(ResourceDiagnosticSeverity.Error, "StorageVolumeReclaimInvalid",
                StorageErrorMessages.VolumeReclaimInvalid, "reclaim"));
        }
        return ValueTask.CompletedTask;
    }
}
