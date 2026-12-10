using System;

namespace Assimalign.Cohesion.Database.Types.Text;

/// <summary>
/// Selects the divisors applied to a document's rank. Unknown bits are ignored.
/// </summary>
[Flags]
public enum TextRankNormalization : int
{
    /// <summary>
    /// Returns the unnormalized rank.
    /// </summary>
    None = 0,

    /// <summary>
    /// Divides by the logarithm of one plus document length, base two for frequency rank and natural for cover density.
    /// </summary>
    LogDocumentLength = 1,

    /// <summary>
    /// Divides by document length.
    /// </summary>
    DocumentLength = 2,

    /// <summary>
    /// Divides cover density by the harmonic mean of the distances between extents.
    /// </summary>
    MeanHarmonicExtentDistance = 4,

    /// <summary>
    /// Divides by the number of distinct lexemes in the document.
    /// </summary>
    UniqueWordCount = 8,

    /// <summary>
    /// Divides by the base-two logarithm of one plus the number of distinct lexemes.
    /// </summary>
    LogUniqueWordCount = 16,

    /// <summary>
    /// Divides by one plus the rank after the other selected normalizations.
    /// </summary>
    RankPlusOne = 32,
}
