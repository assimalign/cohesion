using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Adds storage declaration members to the AppHost surface.
/// </summary>
public static partial class StorageFabricApplicationExtensions
{
    extension(IFabricApplicationResourceCollection resources)
    {
        /// <summary>Gets the section that declares storage resources in this collection.</summary>
        public StorageSection Storage => new(resources);
    }
}
