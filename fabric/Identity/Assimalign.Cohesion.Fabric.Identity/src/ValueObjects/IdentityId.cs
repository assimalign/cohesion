using System;

namespace Assimalign.Cohesion.Fabric;

public partial struct IdentityId
{
    /// <summary>
    /// Derives a stable principal ID from the address of the identity resource.
    /// </summary>
    /// <param name="address">The identity resource's address, which names its tenant and application.</param>
    /// <returns>The principal ID that the address always derives.</returns>
    /// <exception cref="ArgumentException">The address's application or resource has no value.</exception>
    public static IdentityId FromResource(ResourceAddress address)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address.Application.Value, nameof(address));
        ArgumentException.ThrowIfNullOrWhiteSpace(address.Resource.Value, nameof(address));
        return (IdentityId)Guid.AsDeterministicGuid(address.Value);
    }
}
