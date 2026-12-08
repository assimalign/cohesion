using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Adds workloads declaration members to the AppHost surface.
/// </summary>
public static partial class WorkloadsFabricApplicationExtensions
{
    extension(IFabricResourceCollection resources)
    {
        /// <summary>
        /// Gets the section that declares low-level workloads in this collection.
        /// </summary>
        public WorkloadsSection Workloads => new(resources);
    }

    extension(ExternalApplication application)
    {
        /// <summary>
        /// Gets the section that references another application's workloads.
        /// </summary>
        public ExternalWorkloadsSection Workloads => new(application);
    }
}
