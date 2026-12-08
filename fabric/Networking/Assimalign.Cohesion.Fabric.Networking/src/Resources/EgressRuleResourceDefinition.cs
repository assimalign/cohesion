using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.Networking.Internal;

namespace Assimalign.Cohesion.Fabric.Networking;

/// <summary>
/// An egress rule and its apply prerequisites, with the rules an egress rule must meet before it is applied.
/// </summary>
/// <remarks>
/// <para>The rules, each reported as an error diagnostic:</para>
/// <list type="bullet">
/// <item><description><c>NetworkingEgressRuleFromRequired</c> at <c>from</c>: no source resource is set.</description></item>
/// <item><description><c>NetworkingEgressRuleThroughRequired</c> at <c>through</c>: no egress gateway is set.</description></item>
/// <item><description><c>NetworkingEgressRuleHostRequired</c> at <c>host</c>: no host is set.</description></item>
/// <item><description><c>NetworkingEgressRuleHostInvalid</c> at <c>host</c>: a literal host is not a valid host name.</description></item>
/// <item><description><c>NetworkingEgressRulePortInvalid</c> at <c>port</c>: the port is outside 1 to 65535.</description></item>
/// </list>
/// </remarks>
public sealed class EgressRuleResourceDefinition : ResourceDefinition<EgressRuleResource>
{
    /// <summary>
    /// Creates a definition for an egress rule and the resources it must be applied after.
    /// </summary>
    /// <param name="resource">The egress rule.</param>
    /// <param name="dependsOn">The IDs of resources in the same model that must be applied first.</param>
    /// <exception cref="ArgumentNullException"><paramref name="resource"/> or <paramref name="dependsOn"/> is <see langword="null"/>.</exception>
    public EgressRuleResourceDefinition(EgressRuleResource resource, IReadOnlyList<ResourceId> dependsOn) : base(resource, dependsOn)
    {
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    public override ValueTask ValidateAsync(ResourceValidationContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var properties = Resource.Properties;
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
