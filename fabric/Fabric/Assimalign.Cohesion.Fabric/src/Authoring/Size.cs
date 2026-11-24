namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Selects a size defined in the environment.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the authoring contract uses a concrete record for this value.
public sealed record Size
{
    private Size(string name)
    {
        Name = name;
    }

    /// <summary>
    /// Gets the size name used by the environment.
    /// </summary>
    public string Name { get; }
    /// <summary>
    /// Gets the small workload size.
    /// </summary>
    public static Size Small { get; } = new("small");
    /// <summary>
    /// Gets the medium workload size.
    /// </summary>
    public static Size Medium { get; } = new("medium");
    /// <summary>
    /// Gets the large workload size.
    /// </summary>
    public static Size Large { get; } = new("large");
    /// <inheritdoc />
public override string ToString() => Name;
}
