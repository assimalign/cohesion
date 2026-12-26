// Deviates from the repo RootNamespace rule per design decision: linked encoding logic keeps its owning namespace in both assemblies.
namespace Assimalign.Cohesion.Database.Graph.Protocol.Internal;

/// <summary>
/// Keeps the sizes of lists and maps that do not change, so that a larger value around them is measured without a walk.
/// </summary>
internal interface IGraphMeasuredValues
{
    /// <summary>
    /// Gets the size of a list or map that was measured before.
    /// </summary>
    /// <param name="container">The list or map.</param>
    /// <param name="entities">Whether the size covers the content of nodes, relationships and paths.</param>
    /// <param name="size">The size, when it is known.</param>
    /// <returns><see langword="true"/> when the size is known.</returns>
    bool TryGetSize(object container, bool entities, out GraphMeasuredSize size);

    /// <summary>
    /// Offers the size of a list or map that was just measured. The receiver decides whether it keeps it.
    /// </summary>
    /// <param name="container">The list or map.</param>
    /// <param name="entities">Whether the size covers the content of nodes, relationships and paths.</param>
    /// <param name="size">The size.</param>
    void KeepSize(object container, bool entities, GraphMeasuredSize size);
}
