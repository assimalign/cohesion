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
}
