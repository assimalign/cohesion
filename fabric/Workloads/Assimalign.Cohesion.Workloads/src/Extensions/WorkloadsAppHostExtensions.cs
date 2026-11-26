using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Adds workloads authoring members to the AppHost surface.
/// </summary>
public static partial class WorkloadsAppHostExtensions
{
    extension(IResourceScope scope)
    {
        /// <summary>Gets the section that declares low-level workloads in this scope.</summary>
        public WorkloadsSection Workloads => new(scope);
    }

    extension(ExistingApplication application)
    {
        /// <summary>Gets the section that references another application's workloads.</summary>
        public ExistingWorkloadsSection Workloads => new(application);
    }

    extension(Roles)
    {
        /// <summary>Gets the predefined roles for low-level workloads.</summary>
        public static WorkloadsRoles Workloads => new();
    }
}
