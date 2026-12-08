using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.Networking.Internal;

namespace Assimalign.Cohesion.Fabric.Networking;

/// <summary>
/// An exposure and its apply prerequisites, with the rules an exposure must meet before it is applied.
/// </summary>
/// <remarks>
/// <para>The rules, each reported as an error diagnostic:</para>
/// <list type="bullet">
/// <item><description><c>NetworkingExposureTargetRequired</c> at <c>target</c>: no target is set.</description></item>
/// <item><description><c>NetworkingExposurePortRequired</c> at <c>ports</c>: no port is named.</description></item>
/// <item><description><c>NetworkingExposurePortBlank</c> at <c>ports[i]</c>: a port name is empty.</description></item>
/// <item><description><c>NetworkingExposurePortDuplicate</c> at <c>ports[i]</c>: a port name repeats an earlier one.</description></item>
/// <item><description><c>NetworkingExposureRouteRequiresGateway</c> at <c>gateway</c>: a host, a path or prefix stripping
/// is set without a gateway.</description></item>
/// <item><description><c>NetworkingExposureVisibilityWithGateway</c> at <c>visibility</c>: a visibility is set together
/// with a gateway.</description></item>
/// <item><description><c>NetworkingExposureVisibilityInvalid</c> at <c>visibility</c>: the visibility is not a declared value.</description></item>
/// <item><description><c>NetworkingExposurePathInvalid</c> at <c>path</c>: the path does not start with '/'.</description></item>
/// <item><description><c>NetworkingExposurePrefixRequiresPath</c> at <c>stripPrefix</c>: prefix stripping without a route
/// prefix other than '/'.</description></item>
/// <item><description><c>NetworkingExposureHostInvalid</c> at <c>host</c>: a literal host is not a valid host name.</description></item>
/// </list>
/// </remarks>
public sealed class ExposureResourceDefinition : ResourceDefinition<ExposureResource>
{
    /// <summary>
    /// Creates a definition for an exposure and the resources it must be applied after.
    /// </summary>
    /// <param name="resource">The exposure.</param>
    /// <param name="dependsOn">The IDs of resources in the same model that must be applied first.</param>
    /// <exception cref="ArgumentNullException"><paramref name="resource"/> or <paramref name="dependsOn"/> is <see langword="null"/>.</exception>
    public ExposureResourceDefinition(ExposureResource resource, IReadOnlyList<ResourceId> dependsOn) : base(resource, dependsOn)
    {
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    public override ValueTask ValidateAsync(ResourceValidationContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var properties = Resource.Properties;
        if (string.IsNullOrWhiteSpace(properties.Target.Value))
        {
            context.AddDiagnostic(Error("NetworkingExposureTargetRequired", NetworkingErrorMessages.ExposureTargetRequired, "target"));
        }
        if (properties.Ports.Count == 0)
        {
            context.AddDiagnostic(Error("NetworkingExposurePortRequired", NetworkingErrorMessages.ExposurePortRequired, "ports"));
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < properties.Ports.Count; index++)
        {
            var port = properties.Ports[index];
            var path = string.Create(CultureInfo.InvariantCulture, $"ports[{index}]");
            if (string.IsNullOrWhiteSpace(port))
            {
                context.AddDiagnostic(Error("NetworkingExposurePortBlank", NetworkingErrorMessages.ExposurePortBlank, path));
            }
            else if (!seen.Add(port))
            {
                context.AddDiagnostic(Error("NetworkingExposurePortDuplicate", NetworkingErrorMessages.ExposurePortDuplicate, path));
            }
        }
        if (properties.Gateway is null && (properties.Host is not null || properties.Path is not null || properties.StripPrefix))
        {
            context.AddDiagnostic(Error("NetworkingExposureRouteRequiresGateway", NetworkingErrorMessages.ExposureRouteRequiresGateway, "gateway"));
        }
        if (properties.Visibility is { } visibility)
        {
            if (properties.Gateway is not null)
            {
                context.AddDiagnostic(Error("NetworkingExposureVisibilityWithGateway", NetworkingErrorMessages.ExposureVisibilityWithGateway, "visibility"));
            }
            if (!Enum.IsDefined(visibility))
            {
                context.AddDiagnostic(Error("NetworkingExposureVisibilityInvalid", NetworkingErrorMessages.ExposureVisibilityInvalid, "visibility"));
            }
        }
        if (properties.Path is not null && !properties.Path.StartsWith('/'))
        {
            context.AddDiagnostic(Error("NetworkingExposurePathInvalid", NetworkingErrorMessages.ExposurePathInvalid, "path"));
        }
        if (properties.StripPrefix && properties.Path is null or "/")
        {
            context.AddDiagnostic(Error("NetworkingExposurePrefixRequiresPath", NetworkingErrorMessages.ExposurePrefixRequiresPath, "stripPrefix"));
        }
        if (!NetworkingHost.IsValid(properties.Host))
        {
            context.AddDiagnostic(Error("NetworkingExposureHostInvalid", NetworkingErrorMessages.HostInvalid, "host"));
        }
        return ValueTask.CompletedTask;
    }

    private static ResourceDiagnostic Error(string code, string message, string path)
        => new(ResourceDiagnosticSeverity.Error, code, message, path);
}
