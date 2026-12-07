using System;
using System.Globalization;

namespace Assimalign.Cohesion.Fabric.Internal.Serialization;

/// <summary>
/// Maps a <see cref="ResourceOutputReference"/> to and from the <see cref="ResourceAddress.Value"/> form of the
/// resource it names.
/// </summary>
internal static class ResourceOutputAddress
{
    private const int segmentCount = 9;

    /// <summary>
    /// Gets the address of the resource a reference names:
    /// <c>tenants/{tenant}/applications/{application}/providers/{namespace}/{type}/resources/{name}</c>.
    /// </summary>
    internal static string Format(ResourceOutputReference reference)
        => new ResourceAddress(new ApplicationId(new TenantId(reference.Tenant), reference.Application), reference.Resource).Value;

    /// <summary>
    /// Parses an address in the <see cref="ResourceAddress.Value"/> form into a reference to one of its outputs.
    /// </summary>
    /// <exception cref="FormatException">The address does not have the nine segments of a resource address, or a name in it is invalid.</exception>
    /// <exception cref="ArgumentException">The output name is empty or whitespace.</exception>
    internal static ResourceOutputReference Parse(string address, string outputName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputName);
        var parts = address.Split('/');
        if (parts.Length != segmentCount || parts[0] != "tenants" || parts[2] != "applications" || parts[4] != "providers" ||
            parts[7] != "resources")
        {
            throw new FormatException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ModelOutputAddressInvalid, address));
        }
        return new ResourceOutputReference(parts[1], parts[3], new ResourceId(parts[8], new ResourceCategory(parts[5], parts[6])), outputName);
    }
}
