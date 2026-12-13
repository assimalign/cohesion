using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.Networking.Internal;

namespace Assimalign.Cohesion.Fabric.Networking;

/// <summary>
/// Represents an ingress gateway that routes traffic to exposures.
/// </summary>
/// <remarks>
/// A resource model document describes the gateway with <c>listeners</c>, an object keyed by listener name whose
/// values are <c>{ "port": 443, "host": "*.example.com" }</c>. <c>port</c> is required and <c>host</c> is a literal or an
/// output reference.
/// </remarks>
public sealed class GatewayResource : Resource<GatewayResourceProperties>
{
    /// <summary>
    /// Creates a gateway with no listeners.
    /// </summary>
    /// <param name="name">The gateway name.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
    public GatewayResource(ResourceName name)
        : base(name, ResourceCategory.NetworkingGateway, new GatewayResourceProperties())
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    public override ValueTask ValidateAsync(ResourceValidationContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var listeners = Properties!.Listeners;
        if (listeners.Count == 0)
        {
            context.AddDiagnostic(Error("NetworkingGatewayListenerRequired", NetworkingErrorMessages.GatewayListenerRequired, "listeners"));
            return ValueTask.CompletedTask;
        }
        var endpoints = new HashSet<(int Port, ResourceValue<string>? Host)>();
        foreach (var (name, listener) in listeners)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                context.AddDiagnostic(Error("NetworkingGatewayListenerNameInvalid", NetworkingErrorMessages.GatewayListenerNameInvalid, "listeners"));
                continue;
            }
            if (listener is null)
            {
                context.AddDiagnostic(Error("NetworkingGatewayListenerMissing", NetworkingErrorMessages.GatewayListenerMissing, $"listeners.{name}"));
                continue;
            }
            if (!endpoints.Add((listener.Port, NetworkingHost.Normalize(listener.Host))))
            {
                context.AddDiagnostic(Error("NetworkingGatewayListenerDuplicate", NetworkingErrorMessages.GatewayListenerDuplicate, $"listeners.{name}"));
            }
        }
        return ValueTask.CompletedTask;
    }

    private static ResourceDiagnostic Error(string code, string message, string path)
        => new(ResourceDiagnosticSeverity.Error, code, message, path);
}
