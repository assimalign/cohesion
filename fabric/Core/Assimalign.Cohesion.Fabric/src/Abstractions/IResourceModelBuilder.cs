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
    /// Registers a callback to run during build at its position among local resource declarations.
    /// </summary>
    /// <param name="configure">The callback that receives the current context and a builder for this step's declarations.</param>
    /// <returns>The model builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// After the callback returns, the builder processes its registrations before continuing to the next
    /// declaration. External model resolvers run first within the root builder and within each deferred step.
    /// </remarks>
    IResourceModelBuilder Configure(Action<IResourceModelContext, IResourceModelBuilder> configure);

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
    /// <returns>The validated model in declaration order.</returns>
    /// <remarks>
    /// After local declarations are processed, the builder snapshots each resource's binding list when
    /// it begins expanding that resource, once per resource in the build. Binding references are registered
    /// with the same rule and expanded in registration order. The model retains the original resource objects.
    /// </remarks>
    IResourceModel Build();
}
