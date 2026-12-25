// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial record EntitySlot
{
    /// <summary>
    /// Gets the label of the node, or the type of the edge.
    /// </summary>
    public required string Label { get; init; }

    /// <summary>
    /// Gets the name of the property. For a relationship it is the type of the edge.
    /// </summary>
    public required string Property { get; init; }

    public partial string Place => $"{Label}.{Property}";
}
