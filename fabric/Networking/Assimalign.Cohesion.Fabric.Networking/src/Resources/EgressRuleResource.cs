using System;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.Networking.Internal;

namespace Assimalign.Cohesion.Fabric.Networking;

/// <summary>
/// Represents a destination outside the platform that one resource may reach through an egress gateway.
/// </summary>
/// <remarks>
/// A resource model document describes the rule with <c>from</c> (a resource ID), <c>through</c>
/// (<c>{ "resource": ID, "application": ID }</c>), <c>host</c> and <c>port</c>. <c>from</c> is required on read.
/// </remarks>
public sealed class EgressRuleResource : Resource<EgressRuleResourceProperties>
{
    /// <summary>
    /// Creates an egress rule with default properties.
    /// </summary>
    /// <param name="name">The rule name.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
    public EgressRuleResource(ResourceName name)
        : base(name, ResourceCategory.NetworkingEgressRule, new EgressRuleResourceProperties())
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    public override ValueTask ValidateAsync(ResourceValidationContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var properties = Properties!;
        if (string.IsNullOrWhiteSpace(properties.From.Value))
        {
            context.AddDiagnostic(Error("NetworkingEgressRuleFromRequired", NetworkingErrorMessages.EgressRuleFromRequired, "from"));
        }
        if (properties.Through is null)
        {
            context.AddDiagnostic(Error("NetworkingEgressRuleThroughRequired", NetworkingErrorMessages.EgressRuleThroughRequired, "through"));
        }
        if (properties.Host is null)
        {
            context.AddDiagnostic(Error("NetworkingEgressRuleHostRequired", NetworkingErrorMessages.EgressRuleHostRequired, "host"));
        }
        else if (!NetworkingHost.IsValid(properties.Host))
        {
            context.AddDiagnostic(Error("NetworkingEgressRuleHostInvalid", NetworkingErrorMessages.HostInvalid, "host"));
        }
        if (properties.Port is < 1 or > 65535)
        {
            context.AddDiagnostic(Error("NetworkingEgressRulePortInvalid", NetworkingErrorMessages.PortInvalid, "port"));
        }
        return ValueTask.CompletedTask;
    }

    private static ResourceDiagnostic Error(string code, string message, string path)
        => new(ResourceDiagnosticSeverity.Error, code, message, path);
}
