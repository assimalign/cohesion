using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.Networking.Internal;

namespace Assimalign.Cohesion.Fabric.Networking;

/// <summary>
/// Represents named ports of a resource made reachable directly or through a gateway.
/// </summary>
/// <remarks>
/// A resource model document describes the exposure with <c>target</c> (a resource ID), <c>ports</c>,
/// <c>visibility</c> (by name), <c>gateway</c> (<c>{ "resource": ID, "application": ID }</c>, the application only for a
/// remote gateway), <c>host</c>, <c>path</c> and <c>stripPrefix</c>. Only <c>target</c> is required on read.
/// </remarks>
public sealed class ExposureResource : Resource<ExposureResourceProperties>
{
    /// <summary>
    /// Creates an exposure with default properties.
    /// </summary>
    /// <param name="name">The exposure name.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
    public ExposureResource(ResourceName name)
        : base(name, ResourceCategory.NetworkingExposure, new ExposureResourceProperties())
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    public override ValueTask ValidateAsync(ResourceValidationContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var properties = Properties!;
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
