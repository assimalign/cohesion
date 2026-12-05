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
    /// Registers a model resolver to run during build before every local resource declaration.
    /// </summary>
    /// <remarks>
    /// Every external model, including one registered by a deferred step, resolves before the first local
    /// declaration runs, in the order the registrations appear once deferred steps are expanded.
    /// </remarks>
    IResourceModelBuilder AddExternalModel(Func<IResourceModelContext, IResourceModel> configure);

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
