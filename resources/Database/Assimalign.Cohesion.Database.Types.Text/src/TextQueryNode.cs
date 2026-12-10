using System;
using System.Diagnostics;
using System.Linq;

using Assimalign.Cohesion.Database.Types.Text.Internal;

namespace Assimalign.Cohesion.Database.Types.Text;

/// <summary>
/// An immutable node in a full-text query, with explicitly constructed lexemes kept verbatim.
/// </summary>
[DebuggerDisplay("{Kind}")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed class TextQueryNode : IEquatable<TextQueryNode>
{
    private readonly int _operandBytes;
    private readonly int _lastOperandBytes;
    private readonly int _height;

    private TextQueryNode() { }

    private TextQueryNode(string text, TextWeightMask weights, bool isPrefix, int bytes)
    {
        Kind = TextQueryKind.Operand;
        Text = text;
        Weights = weights;
        IsPrefix = isPrefix;
        _operandBytes = _lastOperandBytes = bytes + 1;
    }

    private TextQueryNode(TextQueryKind kind, TextQueryNode left, TextQueryNode? right, int distance)
    {
        Kind = kind;
        Left = left;
        Right = right;
        Distance = distance;
        // Canonical AND/OR syntax elides associative parentheses. A flat run and
        // any grouping of that same run therefore occupy the same nesting level.
        bool associative = kind is TextQueryKind.And or TextQueryKind.Or;
        int leftDepth = left._height + (associative && left.Kind == kind ? 0 : 1);
        int rightDepth = right is null ? 0 : right._height + (associative && right.Kind == kind ? 0 : 1);
        _height = Math.Max(leftDepth, rightDepth);
        _operandBytes = left._operandBytes + (right?._operandBytes ?? 0);
        _lastOperandBytes = (right ?? left)._lastOperandBytes;
        if (_height > TextQuery.MaxNesting) { throw TextException.TooDeep(-1); }
        if (_operandBytes - _lastOperandBytes >= TextQuery.OperandOffsetLimit) { throw TextException.TooLarge(-1); }
    }

    /// <summary>
    /// Gets the empty expression.
    /// </summary>
    public static TextQueryNode Empty { get; } = new();

    /// <summary>
    /// Gets the kind of expression.
    /// </summary>
    public TextQueryKind Kind { get; }

    /// <summary>
    /// Gets the operand's lexeme, or null for other nodes.
    /// </summary>
    public string? Text { get; }

    /// <summary>
    /// Gets the operand's weight filter, with zero selecting every weight.
    /// </summary>
    public TextWeightMask Weights { get; }

    /// <summary>
    /// Gets whether the operand matches lexemes beginning with its text.
    /// </summary>
    public bool IsPrefix { get; }

    /// <summary>
    /// Gets the distance for a phrase node, including the signed result of PostgreSQL stop-word cleanup.
    /// </summary>
    public int Distance { get; }

    /// <summary>
    /// Gets the first child, or null for an operand or the empty expression.
    /// </summary>
    public TextQueryNode? Left { get; }

    /// <summary>
    /// Gets the second child for a binary operation.
    /// </summary>
    public TextQueryNode? Right { get; }

    /// <summary>
    /// Creates an operand without tokenization or folding.
    /// </summary>
    /// <param name="text">The nonempty Unicode lexeme, without nulls, up to 2,046 UTF-8 bytes.</param>
    /// <param name="weights">Allowed weights, or zero for unrestricted matching.</param>
    /// <param name="isPrefix">Whether to match this prefix.</param>
    /// <returns>The operand.</returns>
    /// <exception cref="ArgumentNullException">The text is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The mask contains an undefined bit.</exception>
    /// <exception cref="TextException">The lexeme is empty, contains a null or invalid Unicode, or exceeds the byte limit.</exception>
    public static TextQueryNode Create(string text, TextWeightMask weights = TextWeightMask.None, bool isPrefix = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfGreaterThan((byte)weights, (byte)15);
        if (text.Length == 0 || text.Contains('\0')) { throw new TextException(TextErrorCode.InvalidLexeme, ErrorMessages.InvalidLexeme); }
        int bytes = TextValidation.Utf8Length(text);
        if (bytes > TextQuery.MaxOperandBytes) { throw TextException.TooLarge(-1); }
        return new TextQueryNode(text, weights, isPrefix, bytes);
    }

    /// <summary>
    /// Creates an operator from its child nodes.
    /// </summary>
    /// <param name="kind">Not, And, Or, Phrase or Optional.</param>
    /// <param name="left">The nonempty first child. For Optional this child determines eligibility.</param>
    /// <param name="right">The nonempty second child of a binary operation. Omit for Not.</param>
    /// <param name="distance">The phrase distance from zero through 16,384. Other operators take the default.</param>
    /// <returns>The validated operator.</returns>
    /// <exception cref="ArgumentNullException">The first child is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The kind is not an operator.</exception>
    /// <exception cref="ArgumentException">The number of children does not match the operator.</exception>
    /// <exception cref="TextException">A child is empty, or the distance, nesting or operand area is invalid.</exception>
    public static TextQueryNode Create(TextQueryKind kind, TextQueryNode left, TextQueryNode? right = null, int distance = 1)
    {
        ArgumentNullException.ThrowIfNull(left);
        if (kind is < TextQueryKind.Not or > TextQueryKind.Optional) { throw new ArgumentOutOfRangeException(nameof(kind)); }
        if ((kind == TextQueryKind.Not) != (right is null))
        {
            throw new ArgumentException(ErrorMessages.QueryNodeArity, nameof(right));
        }
        if (left.Kind == TextQueryKind.Empty || right?.Kind == TextQueryKind.Empty)
        {
            throw TextException.Syntax(-1);
        }
        if (kind == TextQueryKind.Phrase)
        {
            if ((uint)distance > TextQuery.MaxDistance) { throw TextException.InvalidDistance(-1); }
        }
        else if (distance != 1) { throw TextException.InvalidDistance(-1); }
        return new TextQueryNode(kind, left, right, kind == TextQueryKind.Phrase ? distance : 0);
    }

    internal static TextQueryNode PhraseAfterCleanup(TextQueryNode left, TextQueryNode right, int distance)
        => new(TextQueryKind.Phrase, left, right, unchecked((short)distance));

    /// <inheritdoc />
    public bool Equals(TextQueryNode? other) => ReferenceEquals(this, other) || (other is not null && Kind == other.Kind
        && TextQueryRendering.Tokens(this).SequenceEqual(TextQueryRendering.Tokens(other)));

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is TextQueryNode node && Equals(node);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var token in TextQueryRendering.Tokens(this)) { hash.Add(token); }
        return hash.ToHashCode();
    }

    /// <inheritdoc />
    public override string ToString() => TextQueryRendering.Format(this);

    private sealed class DebugView
    {
        private readonly TextQueryNode _node;
        public DebugView(TextQueryNode node) { _node = node; }
        public TextQueryKind Kind => _node.Kind;
        public string? Text => _node.Text;
        public TextWeightMask Weights => _node.Weights;
        public bool IsPrefix => _node.IsPrefix;
        public int Distance => _node.Distance;
        public TextQueryNode? Left => _node.Left;
        public TextQueryNode? Right => _node.Right;
    }
}
