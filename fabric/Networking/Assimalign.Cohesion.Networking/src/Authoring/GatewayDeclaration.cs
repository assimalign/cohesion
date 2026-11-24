using System;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Networking;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Declares the listeners of a gateway.
/// </summary>
// Deviates from the repo interface-first rule per design decision: an AppHost writes new() { ... }, so the declaration is a public concrete class.
public sealed class GatewayDeclaration : BindableDeclaration
{
    private DeclarationMap<GatewayListener>? _listeners;

    /// <summary>Sets the gateway's listeners by name.</summary>
    public required DeclarationMap<GatewayListener> Listeners
    {
        [Obsolete(Written.Map, true)]
        get => throw Written.Never();
        set
        {
            Wrote();
            _listeners = Sealed.Map(value, "Listeners");
        }
    }

    protected override void OnDeclare(DeclarationContext context)
    {
        var entries = _listeners!.Entries();
        if (entries.Count == 0)
        {
            throw context.Refuse(ErrorMessages.GatewayListenerRequired);
        }
        for (var index = 0; index < entries.Count; index++)
        {
            var (name, listener) = entries[index];
            Names.Check(name, "a listener name");
            context.Reference(listener.DeclaredHost);
            Names.Host(listener.DeclaredHost, context, wildcard: true);
            var same = entries.Take(index).FirstOrDefault(other => other.Value.ToString() == listener.ToString());
            if (same.Key is not null)
            {
                throw context.Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.GatewayListenerDuplicate, same.Key, name, listener.DeclaredPort));
            }
        }
        context.Remember("listener", entries.Select(listener => listener.Key));
        context.Fact($"listeners {string.Join(", ", entries.Select(listener => listener.Key))}"
            + context.InProcessRule("a loopback listener with the development certificate"));
    }
}
