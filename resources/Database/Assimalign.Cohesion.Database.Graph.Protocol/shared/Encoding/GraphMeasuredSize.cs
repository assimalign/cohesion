// Deviates from the repo RootNamespace rule per design decision: linked encoding logic keeps its owning namespace in both assemblies.
namespace Assimalign.Cohesion.Database.Graph.Protocol.Internal;

/// <summary>
/// The size of one list or map.
/// </summary>
/// <param name="Bytes">The encoded bytes.</param>
/// <param name="Values">The number of values, including the list or map itself.</param>
/// <param name="Depth">The levels of values below the list or map.</param>
internal readonly record struct GraphMeasuredSize(int Bytes, int Values, int Depth);
