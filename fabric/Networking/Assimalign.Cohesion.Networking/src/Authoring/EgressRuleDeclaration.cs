using System.Globalization;

using Assimalign.Cohesion.Networking;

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

    /// <summary>Sets the physical resource whose outbound traffic is allowed.</summary>
    public required PhysicalResource From
    {
        set
        {
            Wrote();
            _from = Points(value, "From");
        }
    }

    /// <summary>Sets the egress gateway through which traffic leaves.</summary>
    public required EgressGateway Through
    {
        set
        {
            Wrote();
            _through = Points(value, "Through");
        }
    }

    /// <summary>Sets the host name.</summary>
    public required PortableValue<string> Host
    {
        set
        {
            Wrote();
            _host = Declared.NotNull(value, "Host");
        }
    }

    /// <summary>Sets the required destination port number.</summary>
    public required int Port
    {
        set
        {
            Wrote();
            _port = value;
        }
    }

    protected override void OnDeclare(DeclarationContext context)
    {
        context.Subject(_from!, "From");
        context.Reference(_through);
        context.Reference(_host);
        Names.Host(_host, context);
        if (_port is < 1 or > 65535)
        {
            throw context.Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.NetworkingPortNumberInvalid, _port));
        }
        context.Fact($"from {_from!.Name} through {_through!.Identity} to "
            + $"{_host!.Describe()}:{_port}");
    }
}
