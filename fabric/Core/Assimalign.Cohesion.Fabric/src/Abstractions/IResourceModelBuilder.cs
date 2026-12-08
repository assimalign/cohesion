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
    /// <param name="resource">The configured resource.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="resource"/> is <see langword="null"/>.</exception>
    IResourceModelBuilder AddResource(IResource resource);

    /// <summary>
    /// Registers a factory to configure a resource during build, in declaration order.
    /// </summary>
    /// <param name="configure">Creates the resource when the model builds.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    IResourceModelBuilder AddResource(Func<IResourceModelContext, IResource> configure);

    /// <summary>
    /// Imports a model whose resources declarations can reference.
    /// </summary>
    /// <param name="model">The model to import.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="model"/> is <see langword="null"/>.</exception>
    IResourceModelBuilder AddRemoteModel(IResourceModel model);

    /// <summary>
    /// Registers a model resolver to run during build before every local resource declaration.
    /// </summary>
    /// <param name="configure">Resolves the model when the model builds.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// Every external model, including one registered by a deferred step, resolves before the first local
    /// declaration runs, in the order the registrations appear once deferred steps are expanded.
    /// </remarks>
    IResourceModelBuilder AddRemoteModel(Func<IResourceModelContext, IResourceModel> configure);

    /// <summary>
    /// Resolves imports, configures local resources and bindings, and builds the resource model.
    /// </summary>
    /// <returns>The model in declaration order.</returns>
    /// <remarks>
    /// <para>
    /// Build runs in three passes over the registrations. It first runs each deferred step in order and puts
    /// the step's registrations at the step's position. It then resolves every external model in that order,
    /// and finally runs the resource declarations in that order.
    /// </para>
    /// <para>
    /// After local declarations, the builder copies each resource's binding list when it begins expanding
    /// that resource. A binding added to a resource during expansion fails the build. A deferred callback or
    /// factory should bind only on a resource it creates, or through an operation that is safe to repeat,
    /// because each build runs it again. The model retains the original resource objects.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">A resource's bindings changed while the build expanded them.</exception>
    IResourceModel Build();
}
