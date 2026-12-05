using System;

namespace Assimalign.Cohesion.Fabric.Networking;

internal static class NetworkingHost
{
    internal static void Validate(ResourceValue<string>? host, string parameterName, bool allowWildcard = false)
    {
        if (host is not ResourceValue<string>.Literal literal)
        {
            return;
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(literal.Value, parameterName);
        var name = allowWildcard && literal.Value.StartsWith("*.", StringComparison.Ordinal)
            ? literal.Value[2..]
            : literal.Value;
        if (Uri.CheckHostName(name) == UriHostNameType.Unknown)
        {
            throw new ArgumentException($"'{literal.Value}' is not a valid host name.", parameterName);
        }
    }

    internal static ResourceValue<string>? Normalize(ResourceValue<string>? host) =>
        host is ResourceValue<string>.Literal literal
            ? new ResourceValue<string>.Literal(literal.Value.TrimEnd('.').ToUpperInvariant())
            : host;
}
