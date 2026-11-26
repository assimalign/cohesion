using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Extends the permissions catalog with storage permissions.
/// </summary>
public static partial class StoragePermissionsExtensions
{
    extension(Permissions)
    {
        /// <summary>Gets the permissions for storage resources.</summary>
        public static StoragePermissions Storage => new();
    }
}
