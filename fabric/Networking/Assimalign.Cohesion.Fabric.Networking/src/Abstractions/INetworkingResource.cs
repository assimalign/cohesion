using Assimalign.Cohesion.Fabric.Networking;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Exposes the listening port and visibility of a network-capable resource.
/// </summary>
public interface INetworkingResource : IResource
{
    /// <summary>
    /// Gets the listening port number.
    /// </summary>
    int Port { get; }

    /// <summary>
    /// Gets who may reach the listening port.
    /// </summary>
    ExposureVisibility Visibility { get; }
}
