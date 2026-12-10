using System;

using Assimalign.Cohesion.Database.Types.Text.Internal;

namespace Assimalign.Cohesion.Database.Types.Text;

/// <summary>
/// An immutable, structurally comparable full-text expression for document-local matching and ranking.
/// </summary>
public sealed class TextQuery : IEquatable<TextQuery>
{
    /// <summary>
    /// The largest accepted query operand, measured in UTF-8 bytes.
    /// </summary>
    public const int MaxOperandBytes = 2046;

    /// <summary>
    /// The exclusive maximum starting byte offset of an operand, counting one terminator per preceding operand.
    /// </summary>
    public const int OperandOffsetLimit = 1048575;

    /// <summary>
    /// The maximum input phrase distance.
    /// </summary>
    public const int MaxDistance = 16384;

    /// <summary>
    /// The maximum number of nested operators or open syntax levels.
    /// </summary>
    public const int MaxNesting = 4096;

    private TextQuery(TextQueryNode root) { Root = root; }

    /// <summary>
    /// Gets the empty query.
    /// </summary>
    public static TextQuery Empty { get; } = new(TextQueryNode.Empty);

    /// <summary>
    /// Gets the complete expression, including optional scoring operands.
    /// </summary>
    public TextQueryNode Root { get; }

    /// <summary>
    /// Creates a query from explicit nodes without analysis.
    /// </summary>
    /// <param name="root">The complete expression.</param>
    /// <returns>The immutable query.</returns>
    /// <exception cref="ArgumentNullException">The root is null.</exception>
    public static TextQuery Create(TextQueryNode root)
    {
        ArgumentNullException.ThrowIfNull(root);
        return root.Kind == TextQueryKind.Empty ? Empty : new TextQuery(root);
    }

    /// <summary>
    /// Parses PostgreSQL operator syntax, analyzing each operand.
    /// </summary>
    /// <param name="analyzer">The analyzer used to normalize query terms.</param>
    /// <param name="text">The input, which may be empty.</param>
    /// <returns>The analyzed expression.</returns>
    /// <exception cref="ArgumentNullException">The analyzer or text is null.</exception>
    /// <exception cref="TextException">The input fails a query or analysis condition.</exception>
    public static TextQuery Parse(TextAnalyzer analyzer, string text)
    {
        ArgumentNullException.ThrowIfNull(analyzer);
        ArgumentNullException.ThrowIfNull(text);
        return Create(TextQueryParser.Operator(analyzer, text));
    }

    /// <summary>
    /// Parses plain text, requiring all analyzed lexemes.
    /// </summary>
    /// <param name="analyzer">The analyzer used to normalize query terms.</param>
    /// <param name="text">The input, which may be empty.</param>
    /// <returns>The analyzed expression.</returns>
    /// <exception cref="ArgumentNullException">The analyzer or text is null.</exception>
    /// <exception cref="TextException">The input fails a query or analysis condition.</exception>
    public static TextQuery ParsePlain(TextAnalyzer analyzer, string text)
    {
        ArgumentNullException.ThrowIfNull(analyzer);
        ArgumentNullException.ThrowIfNull(text);
        return Create(TextQueryParser.Plain(analyzer, text));
    }

    /// <summary>
    /// Parses a phrase with positional gaps for intervening stop words.
    /// </summary>
    /// <param name="analyzer">The analyzer used to normalize query terms.</param>
    /// <param name="text">The input, which may be empty.</param>
    /// <returns>The analyzed expression.</returns>
    /// <exception cref="ArgumentNullException">The analyzer or text is null.</exception>
    /// <exception cref="TextException">The input fails a query or analysis condition.</exception>
    public static TextQuery ParsePhrase(TextAnalyzer analyzer, string text)
    {
        ArgumentNullException.ThrowIfNull(analyzer);
        ArgumentNullException.ThrowIfNull(text);
        return Create(TextQueryParser.Phrase(analyzer, text));
    }

    /// <summary>
    /// Parses websearch text with quoted phrases, exclusions and alternatives.
    /// </summary>
    /// <param name="analyzer">The analyzer used to normalize query terms.</param>
    /// <param name="text">The input, which may be empty.</param>
    /// <returns>The analyzed expression.</returns>
    /// <exception cref="ArgumentNullException">The analyzer or text is null.</exception>
    /// <exception cref="TextException">The input fails a query or analysis condition.</exception>
    public static TextQuery ParseWeb(TextAnalyzer analyzer, string text)
    {
        ArgumentNullException.ThrowIfNull(analyzer);
        ArgumentNullException.ThrowIfNull(text);
        return Create(TextQueryParser.Web(analyzer, text));
    }

    /// <summary>
    /// Parses the Lucene query-string subset, preserving optional scoring clauses.
    /// </summary>
    /// <param name="analyzer">The analyzer used to normalize query terms.</param>
    /// <param name="text">The input, which may be empty.</param>
    /// <returns>The analyzed expression.</returns>
    /// <exception cref="ArgumentNullException">The analyzer or text is null.</exception>
    /// <exception cref="TextException">The input fails a query or analysis condition.</exception>
    public static TextQuery ParseLucene(TextAnalyzer analyzer, string text)
    {
        ArgumentNullException.ThrowIfNull(analyzer);
        ArgumentNullException.ThrowIfNull(text);
        return Create(LuceneQueryParser.Parse(analyzer, text));
    }

    /// <summary>
    /// Reads PostgreSQL tsquery input directly, preserving operand spelling.
    /// </summary>
    /// <param name="text">The query literal.</param>
    /// <returns>The explicit expression.</returns>
    /// <exception cref="ArgumentNullException">The text is null.</exception>
    /// <exception cref="TextException">The input fails a syntax, operand or nesting condition.</exception>
    public static TextQuery ParseLiteral(string text) => Create(TextQueryParser.Literal(text));

    /// <summary>
    /// Reads canonical output, including optional clauses and distances produced by stop-word cleanup.
    /// </summary>
    /// <param name="text">The rendered query.</param>
    /// <returns>The structurally equivalent expression.</returns>
    /// <exception cref="ArgumentNullException">The text is null.</exception>
    /// <exception cref="TextException">The input fails a syntax, operand or nesting condition.</exception>
    public static TextQuery ParseCanonical(string text) => Create(TextQueryParser.Canonical(text));

    /// <summary>
    /// Evaluates the PostgreSQL full-text match operator against an in-memory vector.
    /// </summary>
    /// <param name="vector">The document value.</param>
    /// <returns>Whether the document satisfies the query.</returns>
    /// <exception cref="ArgumentNullException">The vector is null.</exception>
    public bool Matches(TextVector vector)
    {
        ArgumentNullException.ThrowIfNull(vector);
        return TextQueryMatcher.Matches(vector, Root);
    }

    /// <summary>
    /// Computes the document-local frequency and proximity rank with the default D, C, B and A weights.
    /// </summary>
    /// <param name="vector">The document value.</param>
    /// <param name="normalization">The normalization factors to apply, combined by bitwise OR.</param>
    /// <returns>The normalized single-precision score.</returns>
    /// <exception cref="ArgumentNullException">The vector is null.</exception>
    public float Rank(TextVector vector, TextRankNormalization normalization = TextRankNormalization.None)
        => Rank(vector, TextRanking.DefaultWeights, normalization);

    /// <summary>
    /// Computes the document-local frequency and proximity rank with caller-supplied weights.
    /// </summary>
    /// <param name="vector">The document value.</param>
    /// <param name="weights">The first four values weight D, C, B and A respectively. A negative value or NaN selects that weight's default.</param>
    /// <param name="normalization">The normalization factors to apply, combined by bitwise OR.</param>
    /// <returns>The normalized score.</returns>
    /// <exception cref="ArgumentNullException">The vector is null.</exception>
    /// <exception cref="TextException">Fewer than four weights were supplied, or a selected weight exceeds one.</exception>
    public float Rank(TextVector vector, ReadOnlySpan<float> weights, TextRankNormalization normalization = TextRankNormalization.None)
    {
        ArgumentNullException.ThrowIfNull(vector);
        return TextRanking.Rank(vector, Root, weights, normalization);
    }

    /// <summary>
    /// Computes the document-local cover density rank with the default D, C, B and A weights.
    /// </summary>
    /// <param name="vector">The document value.</param>
    /// <param name="normalization">The normalization factors to apply, combined by bitwise OR.</param>
    /// <returns>The normalized single-precision score.</returns>
    /// <exception cref="ArgumentNullException">The vector is null.</exception>
    public float RankCoverDensity(TextVector vector, TextRankNormalization normalization = TextRankNormalization.None)
        => RankCoverDensity(vector, TextRanking.DefaultWeights, normalization);

    /// <summary>
    /// Computes the document-local cover density rank with caller-supplied weights.
    /// </summary>
    /// <param name="vector">The document value.</param>
    /// <param name="weights">The first four values weight D, C, B and A respectively. A negative value or NaN selects that weight's default.</param>
    /// <param name="normalization">The normalization factors to apply, combined by bitwise OR.</param>
    /// <returns>The normalized score.</returns>
    /// <exception cref="ArgumentNullException">The vector is null.</exception>
    /// <exception cref="TextException">Fewer than four weights were supplied, or a selected weight exceeds one.</exception>
    public float RankCoverDensity(TextVector vector, ReadOnlySpan<float> weights, TextRankNormalization normalization = TextRankNormalization.None)
    {
        ArgumentNullException.ThrowIfNull(vector);
        return TextRanking.RankCoverDensity(vector, Root, weights, normalization);
    }

    /// <inheritdoc />
    public bool Equals(TextQuery? other) => other is not null && Root.Equals(other.Root);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is TextQuery query && Equals(query);

    /// <inheritdoc />
    public override int GetHashCode() => Root.GetHashCode();

    /// <summary>
    /// Renders the canonical query, using PostgreSQL spelling for its operators.
    /// </summary>
    /// <returns>The query text or the empty string.</returns>
    public override string ToString() => Root.ToString();
}
