using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Declares resources of one project-backed type on a model. An area exposes it as a property of the model
/// builder, such as <c>builder.Web</c>.
/// </summary>
/// <typeparam name="TResource">The type of resource the builder declares.</typeparam>
/// <typeparam name="TProperties">The type of the resource's properties.</typeparam>
public sealed class ProgramResourceBuilder<TResource, TProperties>
    where TProperties : ProgramResourceProperties
    where TResource : ProgramResource<TProperties>
{
    private readonly IResourceModelBuilder _builder;
    private readonly Func<ResourceName, IResourceModelContext, TResource> _factory = default!;

    /// <summary>
    /// Creates a builder that adds its resources to the given model builder.
    /// </summary>
    /// <param name="builder">The model builder the resources are added to.</param>
    /// <param name="factory">Creates the resource from its name on each build, before the program is set.</param>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="factory"/> is <see langword="null"/>.</exception>
    public ProgramResourceBuilder(
        IResourceModelBuilder builder, 
        Func<ResourceName, IResourceModelContext, TResource> factory)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(factory);

        _builder = builder;
        _factory = factory;
    }

    /// <summary>
    /// Registers a resource that runs the given project, created and configured on each build.
    /// </summary>
    /// <typeparam name="TProject">The project backing the resource.</typeparam>
    /// <param name="name">The resource name.</param>
    /// <param name="configure">The synchronous callback that sets the resource's desired properties.</param>
    /// <returns>The resource model builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// The project's path and assembly name are set on the resource's properties before
    /// <paramref name="configure"/> runs.
    /// </remarks>
    public IResourceModelBuilder AddProject<TProject>(
        ResourceName name,
        Action<IResourceModelContext, TResource> configure) where TProject : IProgramProject<TResource>
    {
        ArgumentNullException.ThrowIfNull(configure);

        return _builder.AddResource(context =>
        {
            TResource resource = _factory.Invoke(
                name,
                context);

            resource.Properties.Program = new ProgramInfo
            {
                ProjectPath = TProject.Path,
                AssemblyName = TProject.AssemblyName
            };

            configure.Invoke(context, resource);

            return resource;
        });
    }
}
