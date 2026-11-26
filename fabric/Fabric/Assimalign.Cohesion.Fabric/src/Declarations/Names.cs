using System;
using System.ComponentModel;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Validates declared names and hosts for fabric packages.
/// </summary>
/// <remarks>For use by provider, fabric or platform packages.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
// Deviates from the repo interface-first rule per design decision: declaration hooks use static helpers to validate resource names and host literals.
public static class Names
{
    /// <summary>
    /// Validates a name against the AppHost label grammar.
    /// </summary>
    /// <param name="name">The name to use.</param>
    /// <param name="what">A phrase naming the input.</param>
    /// <returns>The validated name.</returns>
    /// <exception cref="ArgumentException">The name is invalid.</exception>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static string Check(string name, string what)
    {
        if (ResourceName.IsValid(name, out _) && !name.Contains('.'))
        {
            return name;
        }

        var example = what.Contains("application") ? "orders"
            : what.Contains("role") ? "orders-db-keeper"
            : what.Contains("port") ? "metrics"
            : what.Contains("listener") ? "https"
            : "orders-db";
        throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DeclarationNameInvalid, name, what, example));
    }

    internal static string NotEmpty(string name, string what)
        => string.IsNullOrWhiteSpace(name)
            ? throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.MissingDeclarationName, what))
            : name;

    /// <summary>
    /// Checks the spelling of a literal host name.
    /// </summary>
    /// <param name="host">The value that supplies the host.</param>
    /// <param name="context">The context receiving the declaration.</param>
    /// <param name="wildcard">Whether a leading wildcard is allowed.</param>
    /// <exception cref="InvalidOperationException">The literal is not a host name.</exception>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void Host(PortableValue<string>? host, IResourceDeclarationContext context, bool wildcard = false)
    {
        if (host?.Value.Literal is not { } text)
        {
            return;
        }
        var name = wildcard && text.StartsWith("*.") ? text[2..] : text;
        if (name.Length == 0 || name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '.')))
        {
            throw context.Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.HostNameInvalid, text));
        }
    }
}
