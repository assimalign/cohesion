using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Fabric.Web.Internal;

namespace Assimalign.Cohesion.Fabric.Web;

/// <summary>
/// Requests a replacement of the allowed origins for a Web resource.
/// </summary>
public sealed class SetCorsRequest
{
    /// <summary>
    /// Creates a request from the concrete origins to allow.
    /// </summary>
    /// <param name="allowedOrigins">The allowed origins. An empty list clears them.</param>
    public SetCorsRequest(IReadOnlyList<string> allowedOrigins)
    {
        ArgumentNullException.ThrowIfNull(allowedOrigins);
        var origins = new string[allowedOrigins.Count];
        for (var index = 0; index < origins.Length; index++)
        {
            var origin = allowedOrigins[index];
            if (origin is null || !IsConcreteOrigin(origin))
            {
                throw new ArgumentException(WebErrorMessages.InvalidCorsOrigin, nameof(allowedOrigins));
            }
            origins[index] = origin;
        }
        AllowedOrigins = Array.AsReadOnly(origins);
    }

    /// <summary>
    /// Gets the replacement origins.
    /// </summary>
    public IReadOnlyList<string> AllowedOrigins { get; }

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
