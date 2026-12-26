using System.Collections.Generic;

using Assimalign.Cohesion.Database.Graph.Language;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// A path with what the choice of its anchor needs from the rest of the statement, so that an execution of a
/// kept plan can choose again.
/// </summary>
/// <param name="Pattern">The path pattern.</param>
/// <param name="Anchor">The anchor that the planning chose. A kept plan has a neutral one.</param>
/// <param name="Bound">The variables that have a value before the path runs.</param>
/// <param name="Inputs">The variables that a probe of a point index may read, or null when none is possible.</param>
internal sealed record GraphSharedPathPlan(GqlPathPattern Pattern, GraphAnchor Anchor,
    IReadOnlySet<string> Bound, IReadOnlySet<string>? Inputs) : GraphPathPlan(Pattern, Anchor);
