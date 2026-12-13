using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

using Actions;
using Platforms;

public interface IResourceManagerPipelineBuilder
{
    /// <summary>
    /// Specifies which platform to use in the resource management application pipeline.
    /// </summary>
    /// <param name="name"></param>
    /// <returns></returns>
    IResourceManagerPipelineBuilder UsePlatform(
        PlatformName name);

    /// <summary>
    /// Tenant Level Provider Actions
    /// </summary>
    /// <param name="category"></param>
    /// <param name="name"></param>
    /// <param name="callback"></param>
    /// <returns></returns>
    IResourceManagerPipelineBuilder UseTenantAction(
        ResourceCategory category,
        ResourceName name,
        ResourceActionCallback callback);

    /// <summary>
    /// Application Level provider actions
    /// </summary>
    /// <param name="category"></param>
    /// <param name="name"></param>
    /// <param name="callback"></param>
    /// <returns></returns>
    IResourceManagerPipelineBuilder UseApplicationAction(
        ResourceCategory category,
        ResourceName name,
        ResourceActionCallback callback);

}
