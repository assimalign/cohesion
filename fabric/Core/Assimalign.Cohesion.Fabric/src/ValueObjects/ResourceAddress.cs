using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Locates a resource by pairing its owning scope with its resource ID.
/// </summary>
/// <remarks>
/// <para>The string form is:</para>
/// <code>
/// {scope}/providers/{namespace}/{type}/resources/{name}
/// </code>
/// </remarks>
/// <param name="Scope">The tenant or application that owns the resource.</param>
/// <param name="Resource">The resource within that scope.</param>
public readonly record struct ResourceAddress(ResourceScope Scope, ResourceId Resource)
{
    /// <summary>
    /// Gets the address's string form, or an empty string when the scope or resource has no value.
    /// </summary>
    public string Value => Scope.GetPath() is { Length: > 0 } path && Resource.Value is not null
        ? $"{path}/providers/{Resource.Category.Value}/resources/{Resource.Name.Value}"
        : string.Empty;

    /// <summary>
    /// Returns the address's string form.
    /// </summary>
    /// <returns>The value of <see cref="Value"/>.</returns>
    public override string ToString() => Value;

    /// <summary>
    /// Parses a canonical tenant or application resource address.
    /// </summary>
    /// <param name="value">The canonical address to parse.</param>
    /// <param name="address">The parsed address, or the default value when parsing fails.</param>
    /// <returns>Whether the supplied path is a resource address.</returns>
    public static bool TryParse(string? value, out ResourceAddress address)
    {
        address = default;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }
        var parts = value.Split('/');
        if (parts.Length is not (7 or 9))
        {
            return false;
        }

        var scopeLength = parts.Length - 5;
        if (parts[scopeLength] != "providers" || parts[^2] != "resources")
        {
            return false;
        }

        try
        {
            var scopePath = string.Join('/', parts, 0, scopeLength);
            if (!ResourceScope.TryParse(scopePath, out var scope))
            {
                return false;
            }
            var id = new ResourceId(parts[^1], new ResourceCategory(parts[scopeLength + 1], parts[scopeLength + 2]));
            address = new ResourceAddress(scope, id);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            return false;
        }
    }
}
