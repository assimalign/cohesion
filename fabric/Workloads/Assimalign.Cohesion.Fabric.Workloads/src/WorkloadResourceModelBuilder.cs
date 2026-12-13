using System;

namespace Assimalign.Cohesion.Fabric.Workloads;

/// <summary>
/// Registers project and image workloads to configure during model build.
/// </summary>
/// <remarks>
/// The rules on a workload's own properties run when its resource is validated. The section only records the
/// workload's prerequisites: the volumes it mounts and the local resources whose outputs its settings use.
/// </remarks>
public sealed class WorkloadResourceModelBuilder
{
    private readonly ResourceModelBuilder _builder;

    internal WorkloadResourceModelBuilder(ResourceModelBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        _builder = builder;
    }

    /// <summary>
    /// Adds a workload that runs an image.
    /// </summary>
    /// <param name="name">The workload name.</param>
    /// <param name="image">The image the workload runs.</param>
    /// <param name="configure">Sets the remaining properties when the model builds.</param>
    /// <returns>The builder.</returns>
    public ResourceModelBuilder Add(ResourceName name, string image,
        Action<ResourceModelContext, WorkloadResource>? configure = null)
    {
        return _builder.AddResource(context =>
        {
            var resource = new WorkloadResource(name);
            resource.Properties.Image = image;
            configure?.Invoke(context, resource);
            return Declare(context, resource);
        });
    }

    /// <summary>
    /// Adds a workload that runs a program project.
    /// </summary>
    /// <typeparam name="TProject">The project backing the workload.</typeparam>
    /// <param name="name">The workload name.</param>
    /// <param name="configure">Sets the remaining properties when the model builds.</param>
    /// <returns>The builder.</returns>
    public ResourceModelBuilder AddProject<TProject>(ResourceName name,
        Action<ResourceModelContext, WorkloadResource>? configure = null)
        where TProject : IProgramProject<WorkloadResource>
    {
        return _builder.AddResource(context =>
        {
            var resource = new WorkloadResource(name);
            resource.Properties.Program = new ProgramInfo { ProjectPath = TProject.Path, AssemblyName = TProject.AssemblyName };
            configure?.Invoke(context, resource);
            return Declare(context, resource);
        });
    }

    /// <summary>
    /// Adds a configured workload and records its prerequisites during model build.
    /// </summary>
    /// <param name="resource">The configured workload.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="resource"/> is <see langword="null"/>.</exception>
    public ResourceModelBuilder Add(WorkloadResource resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return _builder.AddResource(context => Declare(context, resource));
    }

    private static WorkloadResource Declare(ResourceModelContext context, WorkloadResource resource)
    {
        foreach (var mount in resource.Properties.Mounts)
        {
            context.Require(mount.Volume);
        }
        foreach (var setting in resource.Properties.Settings.Values)
        {
            if (setting is ResourceValue<string>.Output { Reference: var reference } &&
                context.Scope.IsApplication(out var application) &&
                reference.Tenant == application.Tenant.Name && reference.Application == application.Name)
            {
                context.Require(reference.Resource);
            }
        }
        return resource;
    }
}
