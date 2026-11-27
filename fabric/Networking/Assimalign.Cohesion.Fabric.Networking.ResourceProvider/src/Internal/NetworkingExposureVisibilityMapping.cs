using System;

using StoredExposureVisibility = Assimalign.Cohesion.Fabric.Networking.ResourceModel.ExposureVisibility;

namespace Assimalign.Cohesion.Fabric.Providers.Internal;

internal static class NetworkingExposureVisibilityMapping
{
    internal static StoredExposureVisibility ToStored(ExposureVisibility visibility)
        => visibility switch
        {
            ExposureVisibility.Internal => StoredExposureVisibility.Internal,
            ExposureVisibility.Public => StoredExposureVisibility.Public,
            _ => throw new ArgumentOutOfRangeException(nameof(visibility), visibility, NetworkingErrorMessages.ExposureVisibilityInvalid),
        };
}
