using System.Globalization;

using Assimalign.Cohesion.Fabric.Providers.Internal;

using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Declares which outside host and port a resource may reach through an egress gateway.
/// </summary>
// Deviates from the repo interface-first rule per design decision: an AppHost writes new() { ... }, so the declaration is a public concrete class.
public sealed class EgressRuleDeclaration : ResourceDeclaration
{
    private PhysicalResource? _from;
    private EgressGateway? _through;
    private PortableValue<string>? _host;
    private int _port;

    /// <summary>
    /// Sets the physical resource whose outbound traffic is allowed.
    /// </summary>
    /// <exception cref="FabricDeclarationException">The resource is null.</exception>
    /// <exception cref="System.InvalidOperationException">The member is already assigned or the declaration is closed.</exception>
    public required PhysicalResource From
    {
        set
        {
            Wrote();
            _from = Points(value, "From");
        }
    }

    /// <summary>
    /// Sets the egress gateway through which traffic leaves.
    /// </summary>
    /// <exception cref="FabricDeclarationException">The gateway is null.</exception>
    /// <exception cref="System.InvalidOperationException">The member is already assigned or the declaration is closed.</exception>
    public required EgressGateway Through
    {
        set
        {
            Wrote();
            _through = Points(value, "Through");
        }
    }

    /// <summary>
    /// Sets the host name.
    /// </summary>
    /// <exception cref="FabricDeclarationException">The host is null.</exception>
    /// <exception cref="System.InvalidOperationException">The member is already assigned or the declaration is closed.</exception>
    public required PortableValue<string> Host
    {
        set
        {
            Wrote();
            _host = FabricDeclarationException.ThrowIfNullDeclarationMember(value, "Host");
        }
    }

    /// <summary>
    /// Sets the required destination port number.
    /// </summary>
    /// <exception cref="System.InvalidOperationException">The member is already assigned or the declaration is closed.</exception>
    public required int Port
    {
        set
        {
            Wrote();
            _port = value;
        }
    }

    /// <summary>
    /// Validates the egress source, gateway and destination and records the rule.
    /// </summary>
    /// <param name="context">The context for the egress rule.</param>
    /// <exception cref="System.InvalidOperationException">The source or a reference is unavailable in this scope, or the destination port is invalid.</exception>
    /// <exception cref="FabricDeclarationException">The host is invalid.</exception>
    protected override void OnDeclare(IFabricResourceDeclarationContext context)
    {
        context.Subject(_from!, "From");
        context.Reference(_through);
        context.Reference(_host);
        FabricDeclarationException.ThrowIfInvalidHost(_host, context);
        if (_port is < 1 or > 65535)
        {
            throw context.Refuse(string.Format(CultureInfo.CurrentCulture, NetworkingErrorMessages.NetworkingPortNumberInvalid, _port));
        }
        context.Fact($"from {_from!.Name} through {_through!.Identity} to "
            + $"{((IFabricDeclaredValue<string>)_host!).Describe()}:{_port}");
    }
}
