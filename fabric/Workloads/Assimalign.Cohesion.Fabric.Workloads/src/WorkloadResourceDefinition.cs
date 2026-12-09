using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;

namespace Assimalign.Cohesion.Fabric.Workloads;

/// <summary>
/// The definition of a <see cref="WorkloadResource"/>: the rules its properties must meet and the properties a change
/// may replace.
/// </summary>
/// <remarks>
/// <see cref="ValidateAsync"/> reports each broken rule as an error diagnostic:
/// <list type="bullet">
/// <item><description><c>WorkloadSourceRequired</c>: the workload names neither an image nor a program with a project
/// path or an assembly name.</description></item>
/// <item><description><c>WorkloadSourceAmbiguous</c>: the workload names a standalone image alongside its program.</description></item>
/// <item><description><c>WorkloadTierRequiresProgram</c> at <c>tier</c>: a tier is blank or set without a program.</description></item>
/// <item><description><c>WorkloadReplicasInvalid</c> at <c>replicas</c>: the replica count is below zero.</description></item>
/// <item><description><c>WorkloadStatefulReplicasInvalid</c> at <c>replicas</c>: a stateful workload asks for more
/// than one replica.</description></item>
/// <item><description><c>WorkloadMountRequiresStateful</c> at <c>mounts</c>: a workload that is not stateful mounts a
/// volume.</description></item>
/// <item><description><c>WorkloadMountPathDuplicate</c> at <c>mounts[i].path</c>: two volumes share a mount
/// path.</description></item>
/// </list>
/// </remarks>
public sealed class WorkloadResourceDefinition : ResourceDefinition<WorkloadResource>
{
    private static readonly IReadOnlyList<ResourceWritableProperty> _writable =
    [
        ResourceWritableProperty.Create<WorkloadResourceProperties, int>("replicas",
            static (properties, value) => properties.Replicas = value),
    ];

    /// <summary>
    /// Creates the definition of a workload.
    /// </summary>
    /// <param name="resource">The workload.</param>
    /// <param name="dependsOn">The IDs of the resources the workload depends on.</param>
    public WorkloadResourceDefinition(WorkloadResource resource, IReadOnlyList<ResourceId> dependsOn) : base(resource, dependsOn)
    {
    }

    /// <inheritdoc />
    /// <remarks>A change may replace <c>replicas</c>.</remarks>
    public override IReadOnlyList<ResourceWritableProperty> Writable => _writable;

    /// <inheritdoc />
    public override ValueTask ValidateAsync(ResourceValidationContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var properties = Resource.Properties;
        var hasImage = WorkloadResource.HasImage(properties);
        var hasProgramSource = WorkloadResource.HasProgramSource(properties);
        if (!hasImage && !hasProgramSource)
        {
            context.AddDiagnostic(Error("WorkloadSourceRequired", ErrorMessages.WorkloadSourceRequired, null));
        }
        else if (hasImage && hasProgramSource)
        {
            context.AddDiagnostic(Error("WorkloadSourceAmbiguous", ErrorMessages.WorkloadSourceAmbiguous, null));
        }
        if (properties.Tier is not null && (string.IsNullOrWhiteSpace(properties.Tier) || WorkloadResource.GetProgram(properties) is null))
        {
            context.AddDiagnostic(Error("WorkloadTierRequiresProgram", ErrorMessages.WorkloadTierInvalid, "tier"));
        }
        if (properties.Replicas < 0)
        {
            context.AddDiagnostic(Error("WorkloadReplicasInvalid", ErrorMessages.ReplicasNegative, "replicas"));
        }
        else if (properties.Stateful && properties.Replicas > 1)
        {
            context.AddDiagnostic(Error("WorkloadStatefulReplicasInvalid", ErrorMessages.WorkloadStatefulReplicasInvalid, "replicas"));
        }
        if (!properties.Stateful && properties.Mounts.Count > 0)
        {
            context.AddDiagnostic(Error("WorkloadMountRequiresStateful", ErrorMessages.WorkloadMountRequiresStateful, "mounts"));
        }
        var paths = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < properties.Mounts.Count; index++)
        {
            if (properties.Mounts[index] is { } mount && !paths.Add(mount.Path))
            {
                context.AddDiagnostic(Error("WorkloadMountPathDuplicate",
                    string.Format(CultureInfo.CurrentCulture, ErrorMessages.WorkloadMountPathDuplicate, mount.Path), $"mounts[{index}].path"));
            }
        }
        return ValueTask.CompletedTask;
    }

    private static ResourceDiagnostic Error(string code, string message, string? path)
        => new(ResourceDiagnosticSeverity.Error, code, message, path);
}
