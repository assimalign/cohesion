using Assimalign.Cohesion.Fabric.Storage.ResourceModel;

// Deviates from the repo namespace rule per design decision: an area's resource extensions declare the model's
// namespace, so the members appear wherever the model is imported.
namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides the Storage resource categories, their resource ID helpers and the Storage section of a model builder.
/// </summary>
public static partial class StorageResourceExtensions
{
    extension(ResourceId)
    {
        /// <summary>
        /// Gets the resource ID of the volume with the supplied name.
        /// </summary>
        /// <param name="name">The name of the volume.</param>
        /// <returns>The resource ID in the <c>cohesion.storage/volume</c> category.</returns>
        public static ResourceId GetStorageVolumeId(ResourceName name)
        {
            return new ResourceId(name, ResourceCategory.StorageVolume);
        }
    }

    extension(ResourceCategory)
    {
        /// <summary>
        /// Gets the category of volumes: storage that outlives the workloads that mount it.
        /// </summary>
        public static ResourceCategory StorageVolume => new("cohesion.storage", "volume");
    }

    /// <summary>
    /// Storage extensions for <see cref="ResourceModelBuilder"/>.
    /// </summary>
    /// <param name="builder">The model builder.</param>
    extension(ResourceModelBuilder builder)
    {
        /// <summary>
        /// Gets the Storage section for the application.
        /// </summary>
        public StorageResourceBuilder Storage
        {
            get
            {
                return new(builder);
            }
        }
    }
}
