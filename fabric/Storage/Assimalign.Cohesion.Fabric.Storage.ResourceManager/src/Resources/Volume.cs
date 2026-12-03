using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.ResourceModel;
using Assimalign.Cohesion.Fabric.Storage.ResourceModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Represents a volume that workloads can mount.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the authoring API uses a concrete resource handle to expose its type-specific members.
public sealed class Volume : VolumeResource
{
    internal static ResourceTypeName Type => StorageResourceTypes.Volumes;

    internal Volume(ResourceIdentity identity) : base(identity)
    {
    }
}
