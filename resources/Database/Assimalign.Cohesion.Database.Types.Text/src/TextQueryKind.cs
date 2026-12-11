namespace Assimalign.Cohesion.Database.Types.Text;

/// <summary>
/// Identifies the operation at a full-text query node.
/// </summary>
public enum TextQueryKind : byte
{
    /// <summary>
    /// An empty query.
    /// </summary>
    Empty = 0,

    /// <summary>
    /// A lexeme operand.
    /// </summary>
    Operand = 1,

    /// <summary>
    /// Unary negation.
    /// </summary>
    Not = 2,

    /// <summary>
    /// Both operands are required.
    /// </summary>
    And = 3,

    /// <summary>
    /// Either operand may match.
    /// </summary>
    Or = 4,

    /// <summary>
    /// The operands occur at a specified positional distance.
    /// </summary>
    Phrase = 5,

    /// <summary>
    /// The left operand determines eligibility and the right operand contributes to scoring.
    /// </summary>
    Optional = 6,
}
