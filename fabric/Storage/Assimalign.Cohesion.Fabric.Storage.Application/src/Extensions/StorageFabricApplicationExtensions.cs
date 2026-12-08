namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Adds storage declaration members to the AppHost surface.
/// </summary>
public static partial class StorageFabricApplicationExtensions
{
    extension(IResourceModelBuilder model)
    {
        /// <summary>
        /// Gets the section that declares storage resources in this model.
        /// </summary>
        public StorageSection Storage => new(model);
    }
}
