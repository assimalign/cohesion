using System;

using StoredVolumeAccessMode = Assimalign.Cohesion.Fabric.Storage.ResourceModel.VolumeAccessMode;

namespace Assimalign.Cohesion.Fabric.Providers.Internal;

internal static class StorageVolumeAccessModeMapping
{
    internal static StoredVolumeAccessMode ToStored(VolumeAccessMode accessMode)
        => accessMode switch
        {
            VolumeAccessMode.ReadWriteOnce => StoredVolumeAccessMode.ReadWriteOnce,
            VolumeAccessMode.ReadWriteMany => StoredVolumeAccessMode.ReadWriteMany,
            _ => throw new ArgumentOutOfRangeException(nameof(accessMode), accessMode, StorageErrorMessages.VolumeAccessModeInvalid),
        };
}
