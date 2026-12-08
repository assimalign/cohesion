using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Adds the Workloads provider's authorization members.
/// </summary>
public static partial class WorkloadsAuthorizationExtensions
{
    extension(PredefinedRole)
    {
        /// <summary>
        /// Gets the role that can read, restart and scale a workload.
        /// </summary>
        public static PredefinedRole WorkloadsOperator => PredefinedRole.Create("Cohesion.Workloads", "Operator");
    }

    extension(Permission)
    {
        /// <summary>
        /// Gets the permission to read a workload.
        /// </summary>
        public static Permission WorkloadsRead => Permission.Create(Workload.Type, "read");

        /// <summary>
        /// Gets the permission to restart a workload.
        /// </summary>
        public static Permission WorkloadsRestart => Permission.Create(Workload.Type, "actions/restart");

        /// <summary>
        /// Gets the permission to scale a workload.
        /// </summary>
        public static Permission WorkloadsScale => Permission.Create(Workload.Type, "actions/scale");

        /// <summary>
        /// Gets the permission to pause a workload.
        /// </summary>
        public static Permission WorkloadsPause => Permission.Create(Workload.Type, "actions/pause", isSensitive: true);

        /// <summary>
        /// Gets the permission to resume a workload.
        /// </summary>
        public static Permission WorkloadsResume => Permission.Create(Workload.Type, "actions/resume", isSensitive: true);
    }
}
