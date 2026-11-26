using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Adds storage authoring members to the AppHost surface.
/// </summary>
public static partial class StorageAppHostExtensions
{
    extension(IResourceScope scope)
    {
        /// <summary>Gets the section that declares storage resources in this scope.</summary>
        public StorageSection Storage => new(scope);
    }

    extension(Permissions)
    {
        /// <summary>Gets the permissions for storage resources.</summary>
        public static StoragePermissions Storage => new();
    }
}
