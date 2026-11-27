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

    /// <summary>Sets the gateway's listeners by name.</summary>
    /// <exception cref="FabricDeclarationException">The listener map is null.</exception>
    /// <exception cref="InvalidOperationException">The member is already assigned or the declaration is closed.</exception>
    /// <exception cref="NotSupportedException">The getter is called.</exception>
    public required DeclarationMap<GatewayListener> Listeners
    {
        [Obsolete(DeclarationObsoleteMessages.Map, true)]
        get => throw DeclarationObsoleteMessages.Never();
        set
        {
            Wrote();
            _listeners = DeclarationMap.Freeze(value, "Listeners");
        }
    }

    /// <summary>Validates and records the gateway listeners.</summary>
    /// <param name="context">The context for the gateway.</param>
    /// <exception cref="FabricDeclarationException">A listener name or host is invalid.</exception>
    /// <exception cref="InvalidOperationException">The map has no listeners, a host reference is unavailable in this scope, or listeners repeat a host and port.</exception>
    protected override void OnDeclare(IResourceDeclarationContext context)
    {
        var entries = _listeners!.Entries();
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
