using System;

namespace Assimalign.Cohesion.Fabric.Web;

/// <summary>
/// Declares Web resources on a Fabric resource model builder.
/// </summary>
public sealed class WebApplicationSection
{
    private readonly IResourceModelBuilder _builder;

    internal WebApplicationSection(IResourceModelBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        _builder = builder;
    }

    /// <summary>
    /// Registers a Web resource to configure during application build.
    /// </summary>
    /// <typeparam name="TProject">The project backing the Web resource.</typeparam>
    /// <param name="name">The resource name.</param>
    /// <param name="configure">The synchronous callback that sets the desired Web settings.</param>
    /// <returns>The resource model builder.</returns>
    public IResourceModelBuilder Add<TProject>(ResourceName name,
        Action<IResourceModelContext, WebResource> configure) where TProject : IProgramProject<WebResource>
    {
        ArgumentNullException.ThrowIfNull(configure);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return _builder.AddResource(context =>
        {
            var resource = new WebResource(name, TProject.Path, TProject.AssemblyName);
            configure(context, resource);
            return resource;
        });
    }
}
