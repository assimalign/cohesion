using System;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Fabric.Providers.Internal;

using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Declares how to make a program reachable.
/// </summary>
// Deviates from the repo interface-first rule per design decision: an AppHost writes new() { ... }, so the declaration is a public concrete class.
public sealed class ExposureDeclaration : ResourceDeclaration
{
    private ProgramResource? _target;
    private PortName[]? _ports;
    private ExposureVisibility? _visibility;
    private Gateway? _gateway;
    private PortableValue<string>? _host;
    private string? _path;
    private bool _stripPrefix;

    /// <summary>Sets the program to expose.</summary>
    /// <exception cref="FabricDeclarationException">The target is null.</exception>
    /// <exception cref="InvalidOperationException">The member is already assigned or the declaration is closed.</exception>
    public required ProgramResource Target
    {
        set
        {
            Wrote();
            _target = Points(value, "Target");
        }
    }

    /// <summary>Sets the typed ports to expose in place of the target's default ports.</summary>
    /// <exception cref="FabricDeclarationException">The list or one of its ports is null.</exception>
    /// <exception cref="InvalidOperationException">The member is already assigned or the declaration is closed.</exception>
    /// <exception cref="NotSupportedException">The getter is called.</exception>
    public DeclarationList<PortName> Ports
    {
        [Obsolete(DeclarationObsoleteMessages.List, true)]
        get => throw DeclarationObsoleteMessages.Never();
        set
        {
            Wrote();
            _ports = FabricDeclarationException.ThrowIfInvalidList(value, "Ports");
        }
    }

    /// <summary>Sets who may reach a direct exposure.</summary>
    /// <exception cref="InvalidOperationException">The member is already assigned or the declaration is closed.</exception>
    public ExposureVisibility Visibility
    {
        set
        {
            Wrote();
            _visibility = value;
        }
    }

    /// <summary>Sets the gateway that routes traffic to the target.</summary>
    /// <exception cref="FabricDeclarationException">The gateway is null.</exception>
    /// <exception cref="InvalidOperationException">The member is already assigned or the declaration is closed.</exception>
    public Gateway Gateway
    {
        set
        {
            Wrote();
            _gateway = Points(value, "Gateway");
        }
    }

    /// <summary>Sets the host name.</summary>
    /// <exception cref="FabricDeclarationException">The host is null.</exception>
    /// <exception cref="InvalidOperationException">The member is already assigned or the declaration is closed.</exception>
    public PortableValue<string> Host
    {
        set
        {
            Wrote();
            _host = FabricDeclarationException.ThrowIfNullDeclarationMember(value, "Host");
        }
    }

    /// <summary>Sets the absolute route path on the gateway.</summary>
    /// <exception cref="FabricDeclarationException">The path is null.</exception>
    /// <exception cref="InvalidOperationException">The member is already assigned or the declaration is closed.</exception>
    public string Path
    {
        set
        {
            Wrote();
            _path = FabricDeclarationException.ThrowIfNullDeclarationMember(value, "Path");
        }
    }

    /// <summary>Sets whether the gateway removes the route's path prefix.</summary>
    /// <exception cref="InvalidOperationException">The member is already assigned or the declaration is closed.</exception>
    public bool StripPrefix
    {
        set
        {
            Wrote();
            _stripPrefix = value;
        }
    }

    /// <summary>Validates the target, selected ports and routing options and records the exposure.</summary>
    /// <param name="context">The context for the exposure.</param>
    /// <exception cref="InvalidOperationException">A reference is unavailable in this scope, a route is invalid or already claimed, or the target has no eligible ports or cannot expose a selected port.</exception>
    /// <exception cref="FabricDeclarationException">The host is invalid.</exception>
    protected override void OnDeclare(IResourceDeclarationContext context)
    {
        context.Subject(_target!, "Target");
        context.Reference(_gateway);
        context.Reference(_host);
        if (_path is not null && !_path.StartsWith('/'))
        {
            throw context.Refuse(string.Format(CultureInfo.CurrentCulture, NetworkingErrorMessages.ExposurePathInvalid, _path));
        }
        if (_gateway is null && (_path is not null || _host is not null || _stripPrefix))
        {
            throw context.Refuse(NetworkingErrorMessages.ExposureRouteRequiresGateway);
        }
        if (_gateway is not null && _visibility is not null)
        {
            throw context.Refuse(NetworkingErrorMessages.ExposureVisibilityWithGateway);
        }
        if (_stripPrefix && _path is null or "/")
        {
            throw context.Refuse(NetworkingErrorMessages.ExposureStripNeedsPrefix);
        }
        FabricDeclarationException.ThrowIfInvalidHost(_host, context);
        var known = "Its ports are: " + string.Join(", ", _target!.Ports.Select(port => port.Name)) + ".";
        if (_ports is { Length: 0 })
        {
            throw context.Refuse(string.Format(CultureInfo.CurrentCulture, NetworkingErrorMessages.ExposurePortsEmpty, known));
        }
        foreach (var name in _ports ?? [])
        {
            var mine = name.OwnerType == _target.Identity.Type
                && (name.Owner is null || name.Owner == _target.Identity);
            var port = mine
                ? _target.Ports.FirstOrDefault(candidate => candidate.Name == name.Name)
                : null;
            if (port is null)
            {
                var example = _target.Ports.Any(candidate => candidate.Name == name.Name)
                    ? $"target.Port(\"{name.Name}\")"
                    : "target.Port(\"name\")";
                throw context.Refuse(string.Format(CultureInfo.CurrentCulture, NetworkingErrorMessages.ExposurePortOwnerInvalid,
                    name.Name, name.Owner?.ToString() ?? name.OwnerType.Value, _target.Name, _target.Identity.Type, known, example));
            }
            if (port.Exposure == ProgramPortExposure.Never)
            {
                throw context.Refuse(string.Format(CultureInfo.CurrentCulture, NetworkingErrorMessages.ExposurePortNeverExposed, _target.Name, port.Name));
            }
            if (_ports!.Count(other => other.Name == name.Name) > 1)
            {
                throw context.Refuse(string.Format(CultureInfo.CurrentCulture, NetworkingErrorMessages.ExposurePortDuplicate, name.Name));
            }
        }
        var taken = _ports is not null
            ? _ports.Select(port => port.Name).ToArray()
            : _target.Ports.Where(port => port.Exposure == ProgramPortExposure.ByDefault)
                .Select(port => port.Name).ToArray();
        if (taken.Length == 0)
        {
            throw context.Refuse(string.Format(CultureInfo.CurrentCulture, NetworkingErrorMessages.ExposureNoDefaultPorts, _target.Name, known));
        }
        if (_gateway is not null)
        {
            var route = $"host {_host?.Describe() ?? "(any)"} path {_path ?? "/"}";
            context.Once($"route {_gateway.Identity} {route}", holder =>
                string.Format(CultureInfo.CurrentCulture, NetworkingErrorMessages.ExposureRouteDuplicate, holder, route, _gateway.Name));
        }
        context.Fact($"exposes {_target.Name} ports {string.Join(", ", taken)} "
            + (_ports is not null ? "(AppHost)" : "(the type's exposable ports)"));
        context.Fact(_gateway is null
            ? $"direct, {_visibility ?? ExposureVisibility.Internal}"
            : $"on gateway {_gateway.Identity} path {_path ?? "/"}");
    }
}
