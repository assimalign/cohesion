namespace Assimalign.Cohesion.Database.Graph.Orm.Internal;

/// <summary>
/// Names what a save does, in its order. What goes comes first, because something new can take its place.
/// </summary>
internal enum GraphSaveStep
{
    RemoveEdges,

    RemoveNodes,

    WriteNodes,

    WriteEdges
}
