namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Locates a half-open range in the original document in UTF-16 code units.
/// </summary>
/// <param name="Start">Zero-based start offset.</param>
/// <param name="End">Exclusive end offset.</param>
public sealed record TextRange(int Start, int End);
