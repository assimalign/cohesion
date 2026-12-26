using Assimalign.Cohesion.Database.Graph.Protocol.Internal;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// What a statement has worked out about a list or map that it retains.
/// </summary>
/// <param name="Size">The size with each node, relationship or path as one value of fixed size, when it was measured.</param>
/// <param name="WireSize">The size with the content of nodes, relationships and paths, when it was measured.</param>
/// <param name="Hash">The hash code and the number of values behind it, when it was hashed.</param>
internal readonly record struct GraphContainerFacts(GraphMeasuredSize? Size, GraphMeasuredSize? WireSize, (int Code, int Values)? Hash);
