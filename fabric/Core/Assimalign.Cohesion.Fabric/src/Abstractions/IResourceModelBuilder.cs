using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Collects typed resource declarations and imported models for one application.
/// </summary>
public interface IResourceModelBuilder
{
    /// <summary>
    /// Registers a resource that has already been configured.
    /// </summary>
    IResourceModelBuilder AddResource(IResource resource);

    /// <summary>
    /// Registers a factory to configure a resource during build, in declaration order.
    /// </summary>
    IResourceModelBuilder AddResource(Func<IResourceModelContext, IResource> configure);

    /// <summary>
    /// Imports a model whose resources declarations can reference.
    /// </summary>
    IResourceModelBuilder AddExternalModel(IResourceModel model);

    /// <summary>
    /// Registers a model resolver to run before local resource declarations.
    /// </summary>
    IResourceModelBuilder AddExternalModel(Func<IResourceModelContext, IResourceModel> configure);

    /// <summary>
    /// Resolves imports, configures local resources and bindings, and builds the resource model.
    /// </summary>
    IResourceModel Build();
}
