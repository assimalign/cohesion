namespace Assimalign.Cohesion.Fabric.Workloads;

/// <summary>
/// Exposes workload declarations on the resource model builder.
/// </summary>
public static class WorkloadsModelExtensions
{
    extension(IResourceModelBuilder builder)
    {
        /// <summary>
        /// Gets the section for declaring workloads.
        /// </summary>
        public WorkloadsModelSection Workloads => new(builder);
    }
}
