using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Graph.Language;

/// <summary>
/// Describes the multi-property target of CREATE FULLTEXT INDEX.
/// </summary>
/// <param name="LabelsOrTypes">The alternatives in the schema pattern.</param>
/// <param name="Properties">The indexed keys in field order.</param>
/// <param name="Analyzer">The explicit analyzer, or null for the default.</param>
public sealed record GqlFullTextIndex(IReadOnlyList<string> LabelsOrTypes, IReadOnlyList<string> Properties, string? Analyzer);
