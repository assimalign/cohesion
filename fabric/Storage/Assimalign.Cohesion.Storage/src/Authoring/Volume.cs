using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Storage;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Represents a volume that workloads can mount.
/// </summary>
public sealed class Volume : VolumeResource
{
    internal static ResourceTypeName Type => StorageResourceTypes.Volumes;

    internal Volume(ResourceIdentity identity) : base(identity)
    {
    }
}
