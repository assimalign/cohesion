using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Extends an existing resource
/// </summary>
public interface IResourceBinding
{
    /// <summary>
    /// 
    /// </summary>
    IResource Bounded { get; }

    /// <summary>
    /// 
    /// </summary>
    /// <param name="resource">The incoming resource to bind to.</param>
    void Bind(IResource resource);
}