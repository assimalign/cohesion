namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Describes one classified span in a query snapshot.
/// </summary>
/// <param name="Start">Zero-based UTF-16 offset from the start of the document.</param>
/// <param name="Length">Number of UTF-16 code units, including any embedded line breaks.</param>
/// <param name="Kind">The role of this span in the query.</param>
public readonly record struct LanguageToken(int Start, int Length, LanguageTokenKind Kind);
