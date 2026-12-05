using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Adds networking declaration members to the AppHost surface.
/// </summary>
public static partial class NetworkingFabricApplicationExtensions
{
    extension(IFabricResourceCollection resources)
    {
        /// <summary>
        /// Gets the section that declares networking resources in this collection.
        /// </summary>
        public NetworkingSection Networking => new(resources);
    }

    extension(ExternalApplication application)
    {
        /// <summary>
        /// Gets the section that references another application's networking resources.
        /// </summary>
        public ExternalNetworkingSection Networking => new(application);
    }
}
