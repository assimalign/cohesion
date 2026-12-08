using System;

namespace Assimalign.Cohesion.Fabric.Networking;

/// <summary>
/// Refers to a gateway by its resource ID, in this application or in another one.
/// </summary>
/// <typeparam name="TGateway">The gateway type the reference expects.</typeparam>
/// <remarks>
/// The reference holds IDs only, so it travels in a resource model document. The model builder checks that a local
/// gateway is declared and has the expected type, and that a remote gateway belongs to a model imported from its
/// application.
/// </remarks>
public sealed record NetworkingGatewayReference<TGateway> where TGateway : Resource
{
    /// <summary>
    /// Creates a reference to a gateway.
    /// </summary>
    /// <param name="id">The gateway's resource ID.</param>
    /// <param name="application">The application that declares the gateway, or <see langword="null"/> for this application.</param>
    /// <exception cref="ArgumentException"><paramref name="id"/> is empty.</exception>
    public NetworkingGatewayReference(ResourceId id, ApplicationId? application = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id.Value, nameof(id));
        Id = id;
        Application = application;
    }

    /// <summary>
    /// Gets the gateway's resource ID.
    /// </summary>
    public ResourceId Id { get; }

    /// <summary>
    /// Gets the application that declares the gateway, or <see langword="null"/> when this application declares it.
    /// </summary>
    public ApplicationId? Application { get; }

    /// <summary>
    /// Gets the tenant of the application that declares the gateway, or <see langword="null"/> for this application.
    /// </summary>
    public TenantId? Tenant => Application?.Tenant;

    /// <summary>
    /// Refers to a gateway declared in this application.
    /// </summary>
    /// <param name="gateway">The gateway.</param>
    /// <returns>A reference that names the gateway by its ID and no application.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="gateway"/> is <see langword="null"/>.</exception>
    public static implicit operator NetworkingGatewayReference<TGateway>(TGateway gateway)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        return new(gateway.Id);
    }
}
