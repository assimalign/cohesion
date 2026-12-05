using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.Workloads;

/// <summary>
/// Registers project and image workloads to configure during model build.
/// </summary>
public sealed class WorkloadsModelSection
{
    private readonly IResourceModelBuilder _builder;

    internal WorkloadsModelSection(IResourceModelBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        _builder = builder;
    }

    /// <summary>
    /// Adds a workload that runs an image.
    /// </summary>
    public IResourceModelBuilder Add(ResourceName name, string image,
        Action<IResourceModelContext, WorkloadResource>? configure = null)
    {
        return _builder.AddResource(context =>
        {
            var resource = new WorkloadResource(name, image);
            configure?.Invoke(context, resource);
            return Declare(context, resource);
        });
    }

    /// <summary>
    /// Adds a workload that runs a program project.
    /// </summary>
    public IResourceModelBuilder Add<TProject>(ResourceName name,
        Action<IResourceModelContext, ProgramWorkloadResource>? configure = null)
        where TProject : IProgramProject<ProgramWorkloadResource>
    {
        return _builder.AddResource(context =>
        {
            var resource = new ProgramWorkloadResource(name, TProject.Path, TProject.AssemblyName);
            configure?.Invoke(context, resource);
            return Declare(context, resource);
        });
    }

    /// <summary>
    /// Adds a configured workload and records its prerequisites during model build.
    /// </summary>
    public IResourceModelBuilder Add(IWorkloadResource resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return _builder.AddResource(context => Declare(context, resource));
    }

    private static IWorkloadResource Declare(IResourceModelContext context, IWorkloadResource resource)
    {
        var spec = resource.Spec;
        if (spec.Replicas < 0)
        {
            throw new InvalidOperationException($"Workload '{resource.Name}' must have zero or more replicas.");
        }

        if (spec.Stateful && spec.Replicas > 1)
        {
            throw new InvalidOperationException($"Stateful workload '{resource.Name}' supports at most one replica.");
        }

        if (!spec.Stateful && spec.Mounts.Count > 0)
        {
            throw new InvalidOperationException($"Workload '{resource.Name}' must be stateful to mount a volume.");
        }

        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mount in spec.Mounts)
        {
            if (!paths.Add(mount.Path))
            {
                throw new InvalidOperationException($"Workload '{resource.Name}' has multiple volumes at '{mount.Path}'.");
            }

            context.Require(mount.Volume);
        }

        foreach (var setting in spec.Settings.Values)
        {
            if (setting is ResourceValue<string>.Output { Reference: var reference } &&
                reference.Tenant == context.Tenant.Name && reference.Application == context.Application.Name)
            {
                context.Require(reference.Resource);
            }
        }

        return resource;
    }
}
