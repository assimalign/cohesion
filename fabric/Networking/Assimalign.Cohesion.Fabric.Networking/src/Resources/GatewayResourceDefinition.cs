using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.Networking.Internal;

namespace Assimalign.Cohesion.Fabric.Networking;

/// <summary>
/// A gateway and its apply prerequisites, with the rules a gateway must meet before it is applied.
/// </summary>
/// <remarks>
/// <para>The rules, each reported as an error diagnostic:</para>
/// <list type="bullet">
/// <item><description><c>NetworkingGatewayListenerRequired</c> at <c>listeners</c>: the gateway has no listener.</description></item>
/// <item><description><c>NetworkingGatewayListenerNameInvalid</c> at <c>listeners</c>: a listener name is empty.</description></item>
/// <item><description><c>NetworkingGatewayListenerMissing</c> at <c>listeners.NAME</c>: a listener has no value.</description></item>
/// <item><description><c>NetworkingGatewayListenerDuplicate</c> at <c>listeners.NAME</c>: two listeners have the same host,
/// compared without case and trailing dot, and the same port.</description></item>
/// </list>
/// </remarks>
public sealed class GatewayResourceDefinition : ResourceDefinition<GatewayResource>
{
    /// <summary>
    /// Creates a definition for a gateway and the resources it must be applied after.
    /// </summary>
    /// <param name="resource">The gateway.</param>
    /// <param name="dependsOn">The IDs of resources in the same model that must be applied first.</param>
    /// <exception cref="ArgumentNullException"><paramref name="resource"/> or <paramref name="dependsOn"/> is <see langword="null"/>.</exception>
    public GatewayResourceDefinition(GatewayResource resource, IReadOnlyList<ResourceId> dependsOn) : base(resource, dependsOn)
    {
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    public override ValueTask ValidateAsync(ResourceValidationContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var listeners = Resource.Properties.Listeners;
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
