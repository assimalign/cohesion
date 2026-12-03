using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

public interface IResourceManagerBuilder
{
    /// <summary>
    /// 
    /// </summary>
    /// <param name="provider"></param>
    /// <returns></returns>
    IResourceManagerBuilder AddProvider(IResourceManagerProvider provider);

    /// <summary>
    /// 
    /// </summary>
    /// <param name="configure"></param>
    /// <returns></returns>
    IResourceManagerBuilder AddProvider(Func<IResourceManagerContext, IResourceManagerProvider> configure);

    //IResourceManagerBuilder AddPlatform(IResourceM)

    /// <summary>
    /// 
    /// </summary>
    /// <returns></returns>
    IResourceManager Build();
}
