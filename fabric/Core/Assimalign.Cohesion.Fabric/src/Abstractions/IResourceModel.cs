using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// A resource model represents an entire application and all it's dependencies.
/// </summary>
public interface IResourceModel
{
    /// <summary>
    /// The tenant that the application belongs to.
    /// </summary>
    TenantInfo Tenant { get; }

    /// <summary>
    /// The application that the resource model represents.
    /// </summary>
    ApplicationInfo Application { get; }

    /// <summary>
    /// 
    /// </summary>
    IReadOnlyList<IResourceModelEntry> Entries { get; }
}
