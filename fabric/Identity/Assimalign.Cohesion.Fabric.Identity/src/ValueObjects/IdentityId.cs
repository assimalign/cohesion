using System;

namespace Assimalign.Cohesion.Fabric;

public partial struct IdentityId
{
    /// <summary>
    /// Derives a stable principal ID from the address of the identity resource.
    /// </summary>
    /// <param name="address">The identity resource's scoped address.</param>
    /// <returns>The principal ID that the address always derives.</returns>
    /// <exception cref="ArgumentException">The address's scope or resource has no value.</exception>
    public static IdentityId FromResource(ResourceAddress address)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address.Scope.GetPath(), nameof(address));
        ArgumentException.ThrowIfNullOrWhiteSpace(address.Resource.Value, nameof(address));
        return (IdentityId)Guid.AsDeterministicGuid(address.Value);
    }
}
