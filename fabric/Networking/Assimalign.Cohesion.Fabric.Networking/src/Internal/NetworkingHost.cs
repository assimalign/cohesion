using System;
using System.Globalization;

namespace Assimalign.Cohesion.Fabric.Networking.Internal;

internal static class NetworkingHost
{
    internal static void Validate(ResourceValue<string>? host, string parameterName, bool allowWildcard = false)
    {
        if (host is ResourceValue<string>.Literal literal)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(literal.Value, parameterName);
        }
        if (!IsValid(host, allowWildcard))
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, NetworkingErrorMessages.HostNameInvalid,
                ((ResourceValue<string>.Literal)host!).Value), parameterName);
        }
    }

    // An output reference is resolved at deployment and is not checked here.
    internal static bool IsValid(ResourceValue<string>? host, bool allowWildcard = false)
    {
        if (host is not ResourceValue<string>.Literal literal)
        {
            return true;
        }
        if (string.IsNullOrWhiteSpace(literal.Value))
        {
            return false;
        }
        var name = allowWildcard && literal.Value.StartsWith("*.", StringComparison.Ordinal)
            ? literal.Value[2..]
            : literal.Value;
        return Uri.CheckHostName(name) != UriHostNameType.Unknown;
    }

    internal static ResourceValue<string>? Normalize(ResourceValue<string>? host) =>
        host is ResourceValue<string>.Literal literal
            ? new ResourceValue<string>.Literal(literal.Value.TrimEnd('.').ToUpperInvariant())
            : host;
}
