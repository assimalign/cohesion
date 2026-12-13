using Assimalign.Cohesion.Fabric.Workloads;

// Deviates from the repo namespace rule per design decision: an area's resource extensions declare the model's
// namespace, so the members appear wherever the model is imported.
namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides the Workloads resource category, its resource ID helper and the Workloads section of a model builder.
/// </summary>
public static partial class WorkloadsResourceExtensions
{
    extension(ResourceId)
    {
        /// <summary>
        /// Gets the resource ID of the workload with the supplied name.
        /// </summary>
        /// <param name="name">The name of the workload.</param>
        /// <returns>The resource ID in the <c>cohesion.workloads/workload</c> category.</returns>
        public static ResourceId GetWorkloadId(ResourceName name)
        {
            return new ResourceId(name, ResourceCategory.Workload);
        }
    }

    extension(ResourceCategory)
    {
        /// <summary>
        /// Gets the category of workloads: something to run.
        /// </summary>
        public static ResourceCategory Workload => new("cohesion.workloads", "workload");
    }

    /// <summary>
    /// Workloads extensions for <see cref="ResourceModelBuilder"/>.
    /// </summary>
    /// <param name="builder">The model builder.</param>
    extension(ResourceModelBuilder builder)
    {
        /// <summary>
        /// Gets the Workloads section for the application.
        /// </summary>
        public WorkloadResourceModelBuilder Workloads
        {
            get
            {
                return new(builder);
            }
        }
    }
}
