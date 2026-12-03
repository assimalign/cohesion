namespace Assimalign.Cohesion.Fabric.ResourceModel;

/// <summary>
/// Identifies the portable fabric resource type served by an area driver.
/// </summary>
public interface IFabricDriver
{
    /// <summary>
    /// Gets the resource type fixed by the area driver contract.
    /// </summary>
    ResourceTypeName ResourceType { get; }
}
