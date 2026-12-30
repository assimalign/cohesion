using Assimalign.Cohesion.Database.Graph.Orm;
using Assimalign.Cohesion.Database.Graph.Orm.Internal;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class EntityLink
{
    /// <summary>
    /// Gets the type of the edge between the two entities. One of them can be this edge itself.
    /// </summary>
    public string EdgeType { get; private set; } = "";

    /// <summary>
    /// Gets whether the edge leads from the source to the target.
    /// </summary>
    public bool IsForward { get; private set; }

    public void SetEdge(GraphOrmEdge edge)
    {
        EdgeType = edge.Name;
        IsForward = Navigation == edge.To || Navigation == edge.From.Inverse;
    }
}
