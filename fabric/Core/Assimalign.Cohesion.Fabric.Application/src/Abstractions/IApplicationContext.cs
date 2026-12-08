namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Exposes the services used to run a Fabric application.
/// </summary>
public interface IApplicationContext
{
    /// <summary>
    /// Gets the application's resource model.
    /// </summary>
    IResourceModel Model { get; }
}
