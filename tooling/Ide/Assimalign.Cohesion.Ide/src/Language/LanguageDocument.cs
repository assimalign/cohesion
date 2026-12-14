namespace Assimalign.Cohesion.Ide;

/// <summary>Captures one version of a query document.</summary>
/// <param name="Language">Language id advertised by the tool.</param>
/// <param name="Text">Complete text with original line endings.</param>
/// <param name="TargetNodeId">Bound target, or null for language-only support.</param>
public sealed record LanguageDocument(string Language, string Text, ToolNodeId? TargetNodeId = null);
