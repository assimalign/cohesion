using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Adds the Storage provider's authorization members.
/// </summary>
public static partial class StorageAuthorizationExtensions
{
    extension(Permission)
    {
        /// <summary>Gets the permission to read a volume.</summary>
        public static Permission StorageRead => Permission.Create(Volume.Type, "read");

        /// <summary>Gets the permission to pause a volume.</summary>
        public static Permission StoragePause => Permission.Create(Volume.Type, "actions/pause", isSensitive: true);

        /// <summary>Gets the permission to resume a volume.</summary>
        public static Permission StorageResume => Permission.Create(Volume.Type, "actions/resume", isSensitive: true);
    }
}
