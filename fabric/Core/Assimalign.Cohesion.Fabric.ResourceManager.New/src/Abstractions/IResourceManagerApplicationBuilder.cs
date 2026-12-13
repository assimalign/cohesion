using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

public interface IResourceManagerApplicationBuilder
{
    /// <summary>
    /// 
    /// </summary>
    /// <param name="platform"></param>
    /// <returns></returns>
    IResourceManagerApplicationBuilder AddPlatform(IResourceManagerPlatform platform);

    /// <summary>
    /// 
    /// </summary>
    /// <param name="configure"></param>
    /// <returns></returns>
    IResourceManagerApplicationBuilder AddPlatform(Func<IResourceManagerApplicationContext, IResourceManagerPlatform> configure);

    /// <summary>
    /// 
    /// </summary>
    /// <param name="provider"></param>
    /// <returns></returns>
    IResourceManagerApplicationBuilder AddProvider(IResourceManagerProvider provider);

    /// <summary>
    /// 
    /// </summary>
    /// <param name="configure"></param>
    /// <returns></returns>
    IResourceManagerApplicationBuilder AddProvider(Func<IResourceManagerApplicationContext, IResourceManagerProvider> configure);

    /// <summary>
    /// 
    /// </summary>
    /// <returns></returns>
    IResourceManagerApplication Build();
}
