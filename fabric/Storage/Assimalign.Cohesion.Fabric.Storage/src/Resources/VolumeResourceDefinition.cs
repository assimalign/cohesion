using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.Storage.ResourceModel.Internal;

namespace Assimalign.Cohesion.Fabric.Storage.ResourceModel;

/// <summary>
/// A volume and its apply prerequisites, with the rules a volume must meet before it is applied.
/// </summary>
/// <remarks>
/// <para>The rules, each reported as an error diagnostic:</para>
/// <list type="bullet">
/// <item><description><c>StorageVolumeCapacityInvalid</c> at <c>capacityBytes</c>: the capacity is zero or below.</description></item>
/// <item><description><c>StorageVolumeAccessModeInvalid</c> at <c>accessMode</c>: the access mode is not a declared value.</description></item>
/// <item><description><c>StorageVolumeReclaimInvalid</c> at <c>reclaim</c>: the reclaim policy is not a declared value.</description></item>
/// </list>
/// <para>A change through the API may replace <c>capacityBytes</c>.</para>
/// </remarks>
public sealed class VolumeResourceDefinition : ResourceDefinition<VolumeResource>
{
    private static readonly IReadOnlyList<ResourceWritableProperty> _writable =
    [
        ResourceWritableProperty.Create<VolumeResourceProperties, long>("capacityBytes",
            static (properties, value) => properties.CapacityBytes = value),
    ];

    /// <summary>
    /// Creates a definition for a volume and the resources it must be applied after.
    /// </summary>
    /// <param name="resource">The volume.</param>
    /// <param name="dependsOn">The IDs of resources in the same model that must be applied first.</param>
    /// <exception cref="ArgumentNullException"><paramref name="resource"/> or <paramref name="dependsOn"/> is <see langword="null"/>.</exception>
    public VolumeResourceDefinition(VolumeResource resource, IReadOnlyList<ResourceId> dependsOn) : base(resource, dependsOn)
    {
    }

    /// <inheritdoc />
    public override IReadOnlyList<ResourceWritableProperty> Writable => _writable;

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    public override ValueTask ValidateAsync(ResourceValidationContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var properties = Resource.Properties;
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
