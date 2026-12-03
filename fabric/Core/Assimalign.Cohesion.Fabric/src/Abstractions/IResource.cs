using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Represents a resource and it's state
/// </summary>
public interface IResource
{
    /// <summary>
    /// Gets the uni
    /// </summary>
    ResourceId Id { get; }

    /// <summary>
    /// Gets the name of the resource.
    /// </summary>
    ResourceName Name { get; }

    /// <summary>
    /// Gets the category of the resource.
    /// </summary>
    ResourceCategory Category { get; }

    /// <summary>
    /// 
    /// </summary>
    IResourceBindingCollection Bindings { get; }
}