using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Extends the permissions catalog with low-level workload permissions.
/// </summary>
public static partial class WorkloadsPermissionsAppHostExtensions
{
    extension(Permissions)
    {
        /// <summary>Gets the permissions for low-level workloads.</summary>
        public static WorkloadsPermissions Workloads => new();
    }
}
