using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.Networking;

/// <summary>
/// The desired state of a <c>cohesion.networking/exposure</c> resource: named ports of a target resource, reachable
/// directly or through a gateway.
/// </summary>
/// <remarks>
/// The values are checked when the model is admitted, by <see cref="ExposureResource.ValidateAsync"/>, and not when they are set.
/// </remarks>
public sealed class ExposureResourceProperties : ResourceProperties
{
    /// <summary>
    /// Gets or sets the ID of the resource whose ports are exposed. It must be declared in the same model.
    /// </summary>
    public ResourceId Target { get; set; }

    /// <summary>
    /// Gets the named ports of the target to expose. At least one is required, and no name may repeat.
    /// </summary>
    public IList<string> Ports { get; } = new List<string>();

    /// <summary>
    /// Gets or sets who can reach a direct exposure. <see langword="null"/> without a gateway means
    /// <see cref="ExposureVisibility.Internal"/>. It must stay <see langword="null"/> when a gateway routes the exposure,
    /// because the gateway controls the visibility.
    /// </summary>
    public ExposureVisibility? Visibility { get; set; }

    /// <summary>
    /// Gets or sets the gateway that routes the exposure, or <see langword="null"/> for a direct exposure.
    /// </summary>
    public NetworkingGatewayReference<GatewayResource>? Gateway { get; set; }

    /// <summary>
    /// Gets or sets the host the gateway matches, a literal or an output reference. It requires a gateway.
    /// </summary>
    public ResourceValue<string>? Host { get; set; }

    /// <summary>
    /// Gets or sets the route prefix the gateway matches. It requires a gateway and starts with '/'.
    /// </summary>
    public string? Path { get; set; }

    /// <summary>
    /// Gets or sets whether the gateway removes the route prefix before it forwards a request. It requires a gateway and
    /// a route prefix other than '/'.
    /// </summary>
    public bool StripPrefix { get; set; }
}
