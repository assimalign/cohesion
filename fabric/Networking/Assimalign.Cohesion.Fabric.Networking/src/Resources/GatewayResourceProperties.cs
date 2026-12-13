using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.Networking;

/// <summary>
/// The desired state of a <c>cohesion.networking/gateway</c> resource.
/// </summary>
/// <remarks>
/// The values are checked when the model is admitted, by <see cref="GatewayResource.ValidateAsync"/>, and not when they are set.
/// </remarks>
public sealed class GatewayResourceProperties : ResourceProperties
{
    /// <summary>
    /// Gets the gateway's listeners by name. Names compare ordinally.
    /// </summary>
    public IDictionary<string, GatewayListener> Listeners { get; } = new Dictionary<string, GatewayListener>(StringComparer.Ordinal);
}
