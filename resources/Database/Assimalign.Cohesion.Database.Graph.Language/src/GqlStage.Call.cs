using System.Collections.Generic;
using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Graph.Language;

/// <summary>
/// Runs an inline query per input row in order, joining its exports or preserving the input once for a unit body.
/// </summary>
/// <param name="Body">The inner query.</param>
/// <param name="Imports">The imported variable names; null means an omitted scope clause.</param>
/// <param name="ImportAll">Whether the scope clause is (*).</param>
/// <param name="Optional">Whether a returning invocation with no matches produces one null-extended row.</param>
/// <param name="Location">The source span.</param>
public sealed record GqlCallStage(GqlQueryExpression Body, IReadOnlyList<string>? Imports = null,
    bool ImportAll = false, bool Optional = false, Location? Location = null) : GqlStage(Location);
