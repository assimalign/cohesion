namespace Assimalign.Cohesion.Ide;

/// <summary>Describes a symbol in a query document.</summary>
/// <param name="Range">Text of the symbol in the full document.</param>
/// <param name="Markdown">Description formatted as Markdown.</param>
public sealed record LanguageHover(TextRange Range, string Markdown);
