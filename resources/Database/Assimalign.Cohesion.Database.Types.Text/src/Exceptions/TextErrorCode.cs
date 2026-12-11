namespace Assimalign.Cohesion.Database.Types.Text;

/// <summary>
/// Identifies a text-analysis failure independently of model diagnostic codes.
/// </summary>
public enum TextErrorCode
{
    /// <summary>
    /// The persisted analyzer name is unavailable.
    /// </summary>
    UnknownAnalyzer,
    /// <summary>
    /// The persisted analyzer version differs from the implementation.
    /// </summary>
    AnalyzerVersionMismatch,
    /// <summary>
    /// The input contains an invalid Unicode scalar sequence.
    /// </summary>
    InvalidUnicode,
    /// <summary>
    /// An explicit lexeme is empty, contains a null, or exceeds the byte limit.
    /// </summary>
    InvalidLexeme,
    /// <summary>
    /// The vector's lexeme and position payload exceeds the size limit.
    /// </summary>
    VectorTooLarge,
    /// <summary>
    /// A query contains an unexpected token or an incomplete expression.
    /// </summary>
    QuerySyntax,
    /// <summary>
    /// A query exceeds the operand length or operand offset limit.
    /// </summary>
    QueryTooLarge,
    /// <summary>
    /// Query nesting exceeds the supported limit.
    /// </summary>
    QueryTooDeep,
    /// <summary>
    /// An input phrase distance falls outside the supported range.
    /// </summary>
    InvalidQueryDistance,
    /// <summary>
    /// A Lucene query uses a construct outside the supported subset.
    /// </summary>
    UnsupportedQueryConstruct,
    /// <summary>
    /// Fewer than four rank weights were supplied, or one of the first four exceeds one.
    /// </summary>
    InvalidRankWeights,
}
