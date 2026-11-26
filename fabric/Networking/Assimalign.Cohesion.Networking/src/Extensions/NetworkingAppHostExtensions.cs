using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Adds networking authoring members to the AppHost surface.
/// </summary>
public static partial class NetworkingAppHostExtensions
{
    extension(IResourceScope scope)
    {
        /// <summary>Gets the section that declares networking resources in this scope.</summary>
        public NetworkingSection Networking => new(scope);
    }

    extension(ExistingApplication application)
    {
        /// <summary>Gets the section that references another application's networking resources.</summary>
        public ExistingNetworkingSection Networking => new(application);
    }

    extension(Permissions)
    {
        /// <summary>Gets the permissions for networking resources.</summary>
        public static NetworkingPermissions Networking => new();
    }
}
