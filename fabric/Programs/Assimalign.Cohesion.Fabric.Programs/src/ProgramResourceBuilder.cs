using System;

namespace Assimalign.Cohesion.Fabric;

public sealed class ProgramResourceBuilder<TResource, TProperties>
    where TProperties : ProgramResourceProperties
    where TResource : ProgramResource<TProperties>
{
    private readonly IResourceModelBuilder _builder;
    private readonly Func<ResourceName, IResourceModelContext, TResource> _factory = default!;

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
    /// Registers a Web resource to configure during application build.
    /// </summary>
    /// <typeparam name="TProject">The project backing the Web resource.</typeparam>
    /// <param name="name">The resource name.</param>
    /// <param name="configure">The synchronous callback that sets the desired Web settings.</param>
    /// <returns>The resource model builder.</returns>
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
