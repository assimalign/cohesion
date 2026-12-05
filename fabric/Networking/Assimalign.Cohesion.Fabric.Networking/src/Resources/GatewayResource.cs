using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace Assimalign.Cohesion.Fabric.Networking;

/// <summary>
/// Declares a shared entry point with named listeners.
/// </summary>
public sealed class GatewayResource : Resource
{
    /// <inheritdoc />
    public override ResourceName Name { get; }

    /// <inheritdoc />
    public override ResourceCategory Category { get; }

    /// <summary>
    /// Creates a gateway with one or more listeners.
    /// </summary>
    public GatewayResource(ResourceName name, IReadOnlyDictionary<string, GatewayListener> listeners)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        Name = name;
        Category = NetworkingResourceTypes.Gateways;
        ArgumentNullException.ThrowIfNull(listeners);
        if (listeners.Count == 0)
        {
            throw new ArgumentException("A gateway needs at least one listener.", nameof(listeners));
        }

        var snapshot = new Dictionary<string, GatewayListener>(listeners.Count, StringComparer.Ordinal);
        var endpoints = new HashSet<(int Port, ResourceValue<string>? Host)>();
        foreach (var (listenerName, listener) in listeners)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(listenerName, nameof(listeners));
            ArgumentNullException.ThrowIfNull(listener, nameof(listeners));
            if (!endpoints.Add((listener.Port, NetworkingHost.Normalize(listener.Host))))
            {
                throw new ArgumentException(
                    $"Listener '{listenerName}' repeats another listener's host and port {listener.Port}.",
                    nameof(listeners));
            }

            snapshot.Add(listenerName, listener);
        }

        Listeners = new ReadOnlyDictionary<string, GatewayListener>(snapshot);
    }

    /// <summary>
    /// Gets the gateway's listeners by name.
    /// </summary>
    public IReadOnlyDictionary<string, GatewayListener> Listeners { get; }
}
