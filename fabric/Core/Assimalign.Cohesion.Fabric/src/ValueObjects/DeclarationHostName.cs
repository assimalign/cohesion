using System.Globalization;
using System.Linq;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// The host name portion of a declaration's literal host, without a wildcard prefix.
/// </summary>
internal readonly partial struct DeclarationHostName
{
    /// <summary>
    /// Determines whether the literal contains only host-name characters.
    /// </summary>
    /// <param name="value">The candidate host name.</param>
    /// <param name="message">The reason the host is refused, or null when valid.</param>
    /// <returns>Whether the host name is valid.</returns>
    public static partial bool IsValid(string value, out string? message)
    {
        if (value.Length == 0 || value.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '.')))
        {
            message = FormatRefusal(value);
            return false;
        }

        message = null;
        return true;
    }

    internal static string FormatRefusal(string host)
        => string.Format(CultureInfo.CurrentCulture, ErrorMessages.HostNameInvalid, host);
}
