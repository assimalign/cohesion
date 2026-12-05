using System;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Fabric.Providers.Internal;

using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Declares the listeners of a gateway.
/// </summary>
// Deviates from the repo interface-first rule per design decision: an AppHost writes new() { ... }, so the declaration is a public concrete class.
public sealed class GatewayDeclaration : BindableDeclaration
{
    private DeclarationMap<GatewayListener>? _listeners;

    /// <summary>
    /// Sets the gateway's listeners by name.
    /// </summary>
    /// <exception cref="FabricDeclarationException">The listener map is null.</exception>
    /// <exception cref="InvalidOperationException">The member is already assigned or the declaration is closed.</exception>
    public required DeclarationMap<GatewayListener> Listeners
    {
        set
        {
            Wrote();
            var listeners = FabricDeclarationException.ThrowIfNullDeclarationMember(value, "Listeners");
            ((IFabricDeclarationMap<GatewayListener>)listeners).Freeze("Listeners");
            _listeners = listeners;
        }
    }

    /// <summary>
    /// Validates and records the gateway listeners.
    /// </summary>
    /// <param name="context">The context for the gateway.</param>
    /// <exception cref="FabricDeclarationException">A listener name or host is invalid.</exception>
    /// <exception cref="InvalidOperationException">The map has no listeners, a host reference is unavailable in this scope, or listeners repeat a host and port.</exception>
    protected override void OnDeclare(IFabricResourceDeclarationContext context)
    {
        var entries = ((IFabricDeclarationMap<GatewayListener>)_listeners!).Entries();
        if (entries.Count == 0)
        {
            throw context.Refuse(NetworkingErrorMessages.GatewayListenerRequired);
        }
        for (var index = 0; index < entries.Count; index++)
        {
            var (name, listener) = entries[index];
            FabricDeclarationException.ThrowIfInvalidName(name, "a listener name");
            context.Reference(listener.DeclaredHost);
            FabricDeclarationException.ThrowIfInvalidHost(listener.DeclaredHost, context, wildcard: true);
            var same = entries.Take(index).FirstOrDefault(other => other.Value.ToString() == listener.ToString());
            if (same.Key is not null)
            {
                throw context.Refuse(string.Format(CultureInfo.CurrentCulture, NetworkingErrorMessages.GatewayListenerDuplicate, same.Key, name, listener.DeclaredPort));
            }
        }
        context.Remember("listener", entries.Select(listener => listener.Key));
        context.Fact($"listeners {string.Join(", ", entries.Select(listener => listener.Key))}"
            + context.InProcessRule("a loopback listener with the development certificate"));
    }
}
