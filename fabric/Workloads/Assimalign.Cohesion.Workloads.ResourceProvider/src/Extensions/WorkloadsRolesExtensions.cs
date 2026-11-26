using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Extends the role catalog with low-level workload roles.
/// </summary>
public static partial class WorkloadsRolesExtensions
{
    extension(Roles)
    {
        /// <summary>Gets the predefined roles for low-level workloads.</summary>
        public static WorkloadsRoles Workloads => new();
    }
}
