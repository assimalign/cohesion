using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.Web.Internal;

namespace Assimalign.Cohesion.Fabric.Web;

/// <summary>
/// A Web resource, the properties a remote change may replace, and the rules its properties must meet.
/// </summary>
/// <remarks>
/// <see cref="ValidateAsync"/> reports each broken rule as an error diagnostic:
/// <list type="bullet">
/// <item><description><c>WebProjectPathMissing</c> at <c>program.projectPath</c>: the resource needs a project
/// path or an image.</description></item>
/// <item><description><c>WebCorsOriginInvalid</c> at <c>cors.allowedOrigins[i]</c>: an origin is not an absolute HTTP
/// or HTTPS origin with a host and an optional port.</description></item>
/// </list>
/// </remarks>
public sealed class WebResourceDefinition : ProgramResourceDefinition<WebResource, WebResourceProperties>
{
    private static readonly IReadOnlyList<ResourceWritableProperty> _writable =
    [
        ResourceWritableProperty.Create<WebResourceProperties, WebCorsProperties>(
            "cors", static (properties, value) => properties.Cors = value, WebCorsProperties.Read),
    ];

    /// <summary>
    /// Creates a definition for a Web resource and the resources it must be applied after.
    /// </summary>
    /// <param name="resource">The Web resource's desired state.</param>
    /// <param name="dependsOn">The IDs of resources in the same model that must be applied first.</param>
    /// <exception cref="ArgumentNullException"><paramref name="resource"/> or <paramref name="dependsOn"/> is <see langword="null"/>.</exception>
    public WebResourceDefinition(WebResource resource, IReadOnlyList<ResourceId> dependsOn) : base(resource, dependsOn)
    {
    }

    /// <inheritdoc />
    public override IReadOnlyList<ResourceWritableProperty> Writable => _writable;

    /// <inheritdoc />
    public override ValueTask ValidateAsync(ResourceValidationContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var program = Resource.Properties.Program;
        if (string.IsNullOrWhiteSpace(program?.ProjectPath) && string.IsNullOrWhiteSpace(program?.Image))
        {
            context.AddDiagnostic(new ResourceDiagnostic(ResourceDiagnosticSeverity.Error, "WebProjectPathMissing",
                WebErrorMessages.ProjectPathMissing, "program.projectPath"));
        }
        var origins = Resource.Properties.Cors.AllowedOrigins;
        for (var index = 0; index < origins.Count; index++)
        {
            if (origins[index] is not { } origin || !IsConcreteOrigin(origin))
            {
                context.AddDiagnostic(new ResourceDiagnostic(ResourceDiagnosticSeverity.Error, "WebCorsOriginInvalid",
                    WebErrorMessages.InvalidCorsOrigin, $"cors.allowedOrigins[{index}]"));
            }
        }
        return ValueTask.CompletedTask;
    }

    private static bool IsConcreteOrigin(string origin)
    {
        if (origin.Any(character => char.IsWhiteSpace(character) || char.IsControl(character)) ||
            !Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
        {
            return false;
        }

        var schemeEnd = origin.IndexOf("://", StringComparison.Ordinal);
        return schemeEnd == uri.Scheme.Length && origin[^1] != ':' &&
            origin.AsSpan(schemeEnd + 3).IndexOfAny("/\\?#@*%") < 0;
    }
}
