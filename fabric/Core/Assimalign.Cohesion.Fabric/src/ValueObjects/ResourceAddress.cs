namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Locates a resource across tenants and applications by pairing its application with its resource ID.
/// </summary>
/// <remarks>
/// <para>The string form is:</para>
/// <code>
/// tenants/{tenant}/applications/{application}/providers/{namespace}/{type}/resources/{name}
/// </code>
/// </remarks>
/// <param name="Application">The application that owns the resource.</param>
/// <param name="Resource">The resource within the application.</param>
public readonly record struct ResourceAddress(ApplicationId Application, ResourceId Resource)
{
    /// <summary>
    /// Gets the address's string form, or an empty string when the application or resource has no value.
    /// </summary>
    public string Value => Application.Value is null || Resource.Value is null
        ? string.Empty
        : $"{Application.Value}/providers/{Resource.Category.Value}/resources/{Resource.Name.Value}";

    /// <summary>
    /// Returns the address's string form.
    /// </summary>
    /// <returns>The value of <see cref="Value"/>.</returns>
    public override string ToString() => Value;
}
