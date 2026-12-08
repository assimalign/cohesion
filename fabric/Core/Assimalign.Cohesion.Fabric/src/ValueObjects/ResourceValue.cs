namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// A typed desired value that can be supplied directly or by a resource output.
/// </summary>
/// <typeparam name="T">The type of the value.</typeparam>
public abstract record ResourceValue<T> where T : notnull
{
    private ResourceValue() { }

    /// <summary>
    /// A value supplied by the application declaration.
    /// </summary>
    /// <param name="Value">The declared value.</param>
    public sealed record Literal(T Value) : ResourceValue<T>;

    /// <summary>
    /// A value supplied by a resource at deployment.
    /// </summary>
    /// <param name="Reference">Identifies the resource output that supplies the value.</param>
    public sealed record Output(ResourceOutputReference Reference) : ResourceValue<T>;
}
