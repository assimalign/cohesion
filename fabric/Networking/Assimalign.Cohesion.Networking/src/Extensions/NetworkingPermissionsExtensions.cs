using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Extends the permissions catalog with networking permissions.
/// </summary>
public static partial class NetworkingPermissionsExtensions
{
    extension(Permissions)
    {
        /// <summary>Gets the permissions for networking resources.</summary>
        public static NetworkingPermissions Networking => new();
    }
}
