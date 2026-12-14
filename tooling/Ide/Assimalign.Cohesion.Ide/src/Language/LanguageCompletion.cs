namespace Assimalign.Cohesion.Ide;

/// <summary>Suggests a word or symbol to insert.</summary>
/// <param name="Label">Display name.</param>
/// <param name="Kind">Category used for presentation.</param>
/// <param name="Detail">Optional short description or type.</param>
/// <param name="InsertText">Literal text to insert when different from the label.</param>
public sealed record LanguageCompletion(string Label, LanguageCompletionKind Kind, string? Detail = null, string? InsertText = null);
