
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.Web;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.Serialization.Json;
using Assimalign.Cohesion.Fabric.Web.Internal;

/// <summary>
/// Represents a Web application and its desired settings.
/// </summary>
[ResourceJsonConverter<WebResourceJsonConverter, WebResource>]
public sealed class WebResource : ProgramResource<WebResourceProperties>
{
    /// <summary>
    /// Creates a Web resource with default properties.
    /// </summary>
    /// <param name="name">The resource name.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
    public WebResource(ResourceName name) : base(name, ResourceCategory.WebApp)
    {
        Properties = new WebResourceProperties();
    }


    public override ValueTask ValidateAsync(ResourceValidationContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var program = Properties!.Program;
        if (string.IsNullOrWhiteSpace(program?.ProjectPath) && string.IsNullOrWhiteSpace(program?.Image))
        {
            context.AddDiagnostic(new ResourceDiagnostic(ResourceDiagnosticSeverity.Error, "WebProjectPathMissing",
                WebErrorMessages.ProjectPathMissing, "program.projectPath"));
        }
        var origins = Properties.Cors.AllowedOrigins;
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

    /// <summary>
    /// Creates a reference to this resource's base URL in the given application.
    /// </summary>
    /// <param name="tenant">The owning application's tenant.</param>
    /// <param name="application">The owning application's name.</param>
    /// <returns>The typed output reference.</returns>
    /// <exception cref="ArgumentException"><paramref name="tenant"/> or <paramref name="application"/> is empty or whitespace.</exception>
    public ResourceValue<Uri> ReferenceUrl(TenantName tenant, ApplicationName application)
        => CreateUrlReference(tenant, application, Id);

    /// <summary>
    /// Creates a reference to the base URL of a Web resource in the given application.
    /// </summary>
    /// <param name="tenant">The owning application's tenant.</param>
    /// <param name="application">The owning application's name.</param>
    /// <param name="name">The name of the Web resource.</param>
    /// <returns>The typed output reference.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="tenant"/>, <paramref name="application"/> or <paramref name="name"/> is empty or whitespace.
    /// </exception>
    public static ResourceValue<Uri> ReferenceUrl(TenantName tenant, ApplicationName application, ResourceName name)
        => CreateUrlReference(tenant, application, ResourceId.GetWebAppId(name));

    private static ResourceValue<Uri> CreateUrlReference(TenantName tenant, ApplicationName application, ResourceId id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenant);
        ArgumentException.ThrowIfNullOrWhiteSpace(application);
        return new ResourceValue<Uri>.Output(new ResourceOutputReference(tenant, application, id, "url"));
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
