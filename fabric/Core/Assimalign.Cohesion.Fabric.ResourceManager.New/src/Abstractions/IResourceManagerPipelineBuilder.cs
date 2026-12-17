namespace Assimalign.Cohesion.Fabric.ResourceManager;

using Actions;
using Platforms;

/// <summary>
/// Selects a platform and exposes actions separately for each scope kind.
/// </summary>
public interface IResourceManagerPipelineBuilder
{
    /// <summary>
    /// Specifies which platform to use in the resource management application pipeline.
    /// </summary>
    /// <param name="name">The name of a registered platform.</param>
    /// <returns>The pipeline builder.</returns>
    IResourceManagerPipelineBuilder UsePlatform(
        PlatformName name);

    /// <summary>
    /// Tenant Level Provider Actions
    /// </summary>
    /// <param name="category">The category of the addressed resource.</param>
    /// <param name="name">The tenant action name.</param>
    /// <param name="callback">The callback to invoke for this action.</param>
    /// <returns>The pipeline builder.</returns>
    IResourceManagerPipelineBuilder UseTenantAction(
        ResourceCategory category,
        ResourceName name,
        ResourceActionCallback callback);

    /// <summary>
    /// Application Level provider actions
    /// </summary>
    /// <param name="category">The category of the addressed resource.</param>
    /// <param name="name">The application action name.</param>
    /// <param name="callback">The callback to invoke for this action.</param>
    /// <returns>The pipeline builder.</returns>
    IResourceManagerPipelineBuilder UseApplicationAction(
        ResourceCategory category,
        ResourceName name,
        ResourceActionCallback callback);

}
