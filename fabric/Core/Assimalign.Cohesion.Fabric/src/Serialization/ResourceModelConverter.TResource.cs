using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric.Serialization;

/// <summary>
/// 
/// </summary>
/// <typeparam name="TResource"></typeparam>
public abstract class ResourceConverter<TResource> : ResourceModelConverter where TResource : Resource
{
    /// <summary>
    /// 
    /// </summary>
    /// <param name="reader"></param>
    /// <returns></returns>
    public abstract TResource Read(ResourceModelReader reader);

    /// <summary>
    /// 
    /// </summary>
    /// <param name="resource"></param>
    /// <param name="writer"></param>
    public abstract void Write(TResource resource, ResourceModelWriter writer);
}
