using System;

namespace Assimalign.Cohesion.Fabric.Networking;

/// <summary>
/// Identifies a typed gateway, including its application scope when it is imported.
/// </summary>
public sealed class NetworkingGatewayReference<TGateway> where TGateway : Resource
{
    internal NetworkingGatewayReference(TGateway resource, TenantId? tenant = null, ApplicationId? application = null)
    {
        ArgumentNullException.ThrowIfNull(resource);
        Resource = resource;
        Tenant = tenant;
        Application = application;
    }

    /// <summary>
    /// Gets the typed gateway.
    /// </summary>
    public TGateway Resource { get; }

    /// <summary>
    /// Gets the owning tenant for an imported gateway.
    /// </summary>
    public TenantId? Tenant { get; }

    /// <summary>
    /// Gets the owning application for an imported gateway.
    /// </summary>
    public ApplicationId? Application { get; }

    /// <summary>
    /// References a gateway declared in the current model.
    /// </summary>
    public static implicit operator NetworkingGatewayReference<TGateway>(TGateway gateway) => new(gateway);
}
