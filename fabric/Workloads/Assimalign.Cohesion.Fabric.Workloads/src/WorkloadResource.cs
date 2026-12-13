using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;

namespace Assimalign.Cohesion.Fabric.Workloads;

/// <summary>
/// A workload: a container image or a program that the platform runs.
/// </summary>
public sealed class WorkloadResource : Resource<WorkloadResourceProperties>
{
    /// <summary>
    /// Creates a workload with default properties.
    /// </summary>
    /// <param name="name">The name of the workload.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or white space.</exception>
    public WorkloadResource(ResourceName name)
        : base(name, ResourceCategory.Workload, new WorkloadResourceProperties())
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
    }


    /// <summary>
    /// Gets the image and, when supplied, the program by assembly name or project path, with its tier.
    /// </summary>
    /// <exception cref="InvalidOperationException">The properties have no source or declare both a standalone image and a program.</exception>
    /// <exception cref="ArgumentException">The tier is empty or white space.</exception>
    public WorkloadResourceBuilder Source
    {
        get
        {
            if (HasImage(Properties!))
            {
                return HasProgramSource(Properties!)
                    ? throw new InvalidOperationException(ErrorMessages.WorkloadSourceAmbiguous)
                    : WorkloadResourceBuilder.FromImage(Properties!.Image!);
            }

            var image = GetProgramImage(Properties!);
            var program = GetProgram(Properties!);
            if (program is not null)
            {
                return WorkloadResourceBuilder.FromProgram(program, Properties!.Tier, image);
            }
            return image is not null
                ? WorkloadResourceBuilder.FromImage(image)
                : throw new InvalidOperationException(ErrorMessages.WorkloadSourceRequired);
        }
    }

    internal static bool HasImage(WorkloadResourceProperties properties) => !string.IsNullOrWhiteSpace(properties.Image);

    internal static bool HasProgramSource(WorkloadResourceProperties properties)
        => GetProgram(properties) is not null || GetProgramImage(properties) is not null;

    internal static string? GetProgramImage(WorkloadResourceProperties properties)
        => string.IsNullOrWhiteSpace(properties.Program?.Image) ? null : properties.Program.Image;

    // The program by assembly name, else by project path, or null when the properties name no program.
    internal static string? GetProgram(WorkloadResourceProperties properties)
    {
        var program = properties.Program;
        if (program is null)
        {
            return null;
        }
        return !string.IsNullOrWhiteSpace(program.AssemblyName) ? program.AssemblyName
            : !string.IsNullOrWhiteSpace(program.ProjectPath) ? program.ProjectPath
            : null;
    }

    /// <inheritdoc />
    public override ValueTask ValidateAsync(ResourceValidationContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var properties = Properties!;
        var hasImage = HasImage(properties);
        var hasProgramSource = HasProgramSource(properties);
        if (!hasImage && !hasProgramSource)
        {
            context.AddDiagnostic(Error("WorkloadSourceRequired", ErrorMessages.WorkloadSourceRequired, null));
        }
        else if (hasImage && hasProgramSource)
        {
            context.AddDiagnostic(Error("WorkloadSourceAmbiguous", ErrorMessages.WorkloadSourceAmbiguous, null));
        }
        if (properties.Tier is not null && (string.IsNullOrWhiteSpace(properties.Tier) || GetProgram(properties) is null))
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
