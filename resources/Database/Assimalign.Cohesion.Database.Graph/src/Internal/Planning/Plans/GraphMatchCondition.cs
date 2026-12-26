using Assimalign.Cohesion.Database.Graph.Language;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// One operand of the top-level AND of a MATCH's WHERE.
/// </summary>
/// <param name="Expression">The operand.</param>
/// <param name="Variables">The variables that the clause declares and the operand names.</param>
/// <param name="ByElement">Whether a match tests it at the node or edge that binds the last of them.</param>
internal readonly record struct GraphMatchCondition(GqlExpression Expression, string[] Variables, bool ByElement);
