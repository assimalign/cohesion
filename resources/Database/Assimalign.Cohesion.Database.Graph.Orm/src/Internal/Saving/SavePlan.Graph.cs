using System.Collections.Generic;

using Assimalign.Cohesion.Database.Graph.Orm.Internal;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class SavePlan
{
    /// <summary>
    /// Gets the statements in the order to send them.
    /// </summary>
    public IReadOnlyList<GraphSaveStatement> Statements => field ??= GraphSaveStatement.Create(this);
}
