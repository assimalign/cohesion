using System.Globalization;

using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// A single label used to name an application, resource, or declaration member.
/// </summary>
internal readonly partial struct DeclarationName
{
    /// <summary>
    /// Determines whether the name is a single lowercase resource label.
    /// </summary>
    /// <param name="value">The candidate name.</param>
    /// <param name="message">The reason the name is refused, or null when valid.</param>
    /// <returns>Whether the name is valid.</returns>
    public static partial bool IsValid(string value, out string? message)
    {
        if (ResourceName.IsValid(value, out _) && !value.Contains('.'))
        {
            message = null;
            return true;
        }

        message = FormatRefusal(value, "a resource name");
        return false;
    }

    internal static string FormatRefusal(string name, string what)
    {
        var example = what.Contains("application") ? "orders"
            : what.Contains("role") ? "orders-db-keeper"
            : what.Contains("port") ? "metrics"
            : what.Contains("listener") ? "https"
            : "orders-db";

        return string.Format(CultureInfo.CurrentCulture, ErrorMessages.DeclarationNameInvalid, name, what, example);
    }
}
