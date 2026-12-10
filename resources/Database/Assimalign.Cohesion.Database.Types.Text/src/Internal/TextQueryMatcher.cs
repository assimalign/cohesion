// Document and phrase execution follow PostgreSQL REL_17_11 src/backend/utils/adt/tsvector_op.c.
// The PostgreSQL licence is in docs/POSTGRESQL_LICENSE.txt.
using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Types.Text.Internal;

/// <summary>
/// Executes query nodes against a vector or against the cover scorer's matching positions.
/// </summary>
internal sealed class TextQueryMatcher
{
    private readonly Stack<Frame> _stack;
    private readonly CoverCursors? _cursors;

    private TextQueryMatcher(int depth = 0, int joins = 0)
    {
        _stack = new Stack<Frame>(depth);
        if (joins != 0) { _cursors = new CoverCursors(joins, depth); }
    }

    // Each positional binary operator occurrence can create one merge cursor.
    // Explicitly shared nodes get independent cursors for their independent reads.
    internal static TextQueryMatcher ForCover(TextQueryNode root)
    {
        var pending = new Stack<(TextQueryNode Node, int Depth, bool Positions)>();
        pending.Push((root, 0, false));
        int depth = 0, joins = 0;
        while (pending.TryPop(out var visit))
        {
            TextQueryNode node = visit.Node;
            depth = Math.Max(depth, visit.Depth);
            if (node.Kind == TextQueryKind.Optional)
            {
                pending.Push((node.Left!, visit.Depth, visit.Positions));
                continue;
            }

            bool positions = visit.Positions || node.Kind == TextQueryKind.Phrase;
            if (node.Right is { } right)
            {
                if (positions) { joins++; }
                pending.Push((right, visit.Depth + 1, positions));
            }
            if (node.Left is { } left) { pending.Push((left, visit.Depth + 1, positions)); }
        }

        return new TextQueryMatcher(depth, joins);
    }

    /// <summary>
    /// Evaluates the document-local PostgreSQL match operator.
    /// </summary>
    /// <param name="vector">The vector supplying the lexemes, weights and positions.</param>
    /// <param name="root">The validated query expression.</param>
    /// <param name="streamPositions">Use bounded position cursors when checking a cover scorer's optional clause.</param>
    /// <returns>Whether the vector satisfies the expression.</returns>
    internal static bool Matches(TextVector vector, TextQueryNode root, bool streamPositions = false)
    {
        var matcher = streamPositions ? ForCover(root) : new TextQueryMatcher();
        return matcher.Execute(root, (operand, positions) => Lookup(vector, operand, positions));
    }

    /// <summary>
    /// Evaluates Boolean and phrase nodes on an explicit stack shared by matching and cover search.
    /// </summary>
    /// <param name="root">The validated query expression.</param>
    /// <param name="operand">Looks up an operand, supplying its sorted positions when requested.</param>
    /// <returns>Whether the supplied operands satisfy the expression.</returns>
    internal bool Execute(TextQueryNode root, Func<TextQueryNode, bool, TextMatchPositions> operand)
    {
        _cursors?.Reset();
        TextQueryNode node = root;
        bool positions = false;
        while (true)
        {
            while (node.Kind is not (TextQueryKind.Empty or TextQueryKind.Operand))
            {
                // The optional child contributes to scoring but never gates a match.
                if (node.Kind != TextQueryKind.Optional)
                {
                    _stack.Push(new Frame(node, positions));
                    positions |= node.Kind == TextQueryKind.Phrase;
                }

                node = node.Left!;
            }

            TextMatchPositions result = node.Kind == TextQueryKind.Empty ? TextMatchPositions.No : operand(node, positions);
            while (true)
            {
                if (!_stack.TryPop(out Frame frame))
                {
                    return result.IsMatch;
                }

                TextQueryKind kind = frame.Node.Kind;
                if (kind == TextQueryKind.Not)
                {
                    result = result.Invert(frame.Positions);
                    continue;
                }

                bool phrase = kind == TextQueryKind.Phrase;
                if (frame.HasLeft)
                {
                    result = frame.Positions || phrase
                        ? Combine(frame.Node, frame.Left, result, frame.Positions)
                        : result;
                    continue;
                }

                // Above a phrase we can decide an OR from its first hit. Inside a
                // phrase every matching endpoint matters, including unknowns.
                bool skipRight = kind == TextQueryKind.Or
                    ? !frame.Positions && result.IsMatch
                    : !result.IsMatch && !result.IsUnknown;
                if (skipRight)
                {
                    result = result.IsMatch ? TextMatchPositions.Yes : TextMatchPositions.No;
                    continue;
                }

                _stack.Push(new Frame(frame.Node, frame.Positions, result));
                positions = frame.Positions || phrase;
                node = frame.Node.Right!;
                break;
            }
        }
    }

    /// <summary>
    /// Locates the beginning of the candidate range in the vector's Unicode scalar ordering.
    /// </summary>
    /// <param name="vector">The ordered vector.</param>
    /// <param name="term">The requested lexeme or prefix.</param>
    /// <returns>The first lexeme at or after the term, or the lexeme count at the end.</returns>
    internal static int FindFirst(TextVector vector, string term)
    {
        int low = 0, high = vector.Lexemes.Count;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (TextValidation.Compare(vector.Lexemes[middle].Text, term) < 0)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    /// <summary>
    /// Checks the operand spelling against one vector lexeme without applying analysis.
    /// </summary>
    /// <param name="candidate">The vector lexeme.</param>
    /// <param name="term">The query operand.</param>
    /// <param name="prefix">Whether the operand selects every lexeme beginning with the term.</param>
    /// <returns>Whether the two spellings meet the operand's comparison.</returns>
    internal static bool MatchesTerm(string candidate, string term, bool prefix)
        => prefix ? candidate.StartsWith(term, StringComparison.Ordinal) : candidate == term;

    private static TextMatchPositions Lookup(TextVector vector, TextQueryNode operand, bool positions)
    {
        string term = operand.Text!;
        List<int>? points = null;
        int matchingTerms = 0;
        for (int i = FindFirst(vector, term); i < vector.Lexemes.Count; i++)
        {
            TextLexeme lexeme = vector.Lexemes[i];
            if (!MatchesTerm(lexeme.Text, term, operand.IsPrefix))
            {
                break;
            }

            // REL_17_11 checkclass_str accepts a stripped lexeme regardless of weight.
            // Any stripped prefix candidate makes the whole position set uncertain.
            if (lexeme.Positions.Count == 0)
            {
                return positions ? TextMatchPositions.Unknown : TextMatchPositions.Yes;
            }

            if (!positions && operand.Weights == 0)
            {
                return TextMatchPositions.Yes;
            }

            if (!operand.IsPrefix && operand.Weights == 0)
            {
                return TextMatchPositions.At(lexeme.Positions);
            }

            matchingTerms++;
            for (int j = 0; j < lexeme.Positions.Count; j++)
            {
                TextPosition point = lexeme.Positions[j];
                if (operand.Weights != 0 && ((int)operand.Weights & (1 << (int)point.Weight)) == 0)
                {
                    continue;
                }

                if (!positions)
                {
                    return TextMatchPositions.Yes;
                }

                (points ??= new List<int>(lexeme.Positions.Count)).Add(point.Position);
            }

            if (!operand.IsPrefix)
            {
                break;
            }
        }

        if (points is null)
        {
            return TextMatchPositions.No;
        }

        int[] found = points.ToArray();
        if (matchingTerms < 2)
        {
            return TextMatchPositions.At(found, found.Length);
        }

        Array.Sort(found);
        int distinct = 1;
        for (int i = 1; i < found.Length; i++)
        {
            if (found[i] != found[distinct - 1])
            {
                found[distinct++] = found[i];
            }
        }

        return TextMatchPositions.At(found, distinct);
    }

    private TextMatchPositions Combine(TextQueryNode node, TextMatchPositions left, TextMatchPositions right,
        bool positions)
    {
        bool union = node.Kind == TextQueryKind.Or;
        bool leftAbsent = !left.IsMatch && !left.IsUnknown;
        bool rightAbsent = !right.IsMatch && !right.IsUnknown;
        if (rightAbsent && (!union || leftAbsent))
        {
            return TextMatchPositions.No;
        }

        if (left.IsUnknown || right.IsUnknown)
        {
            // @@ collapses uncertainty at the outermost phrase, before Boolean NOT.
            return positions ? TextMatchPositions.Unknown : TextMatchPositions.No;
        }

        int leftOffset, rightOffset, width;
        if (node.Kind == TextQueryKind.Phrase)
        {
            leftOffset = node.Distance + right.Width;
            rightOffset = 0;
            width = left.Width + leftOffset;
        }
        else
        {
            // A failing OR branch has no extent, even when its terms were present.
            int leftWidth = left.IsMatch ? left.Width : 0;
            int rightWidth = right.IsMatch ? right.Width : 0;
            width = Math.Max(leftWidth, rightWidth);
            leftOffset = width - leftWidth;
            rightOffset = width - rightWidth;
        }

        // Away from either input's endpoints, its default truth is its complement flag.
        // Emit just those positions where the combined truth differs from that default.
        bool complement = CombineAt(union, left.Complement, right.Complement);
        if (!positions && complement)
        {
            return TextMatchPositions.Yes;
        }

        bool emitLeft = CombineAt(union, !left.Complement, right.Complement) != complement;
        bool emitRight = CombineAt(union, left.Complement, !right.Complement) != complement;
        bool emitBoth = CombineAt(union, !left.Complement, !right.Complement) != complement;
        var merge = new PositionMerge(leftOffset, rightOffset, emitLeft, emitRight, emitBoth);
        if (_cursors is not null)
        {
            int cursor = _cursors.Open(merge, left, right);
            if (positions) { return TextMatchPositions.FromCursor(cursor, complement, width); }
            return cursor != 0 ? TextMatchPositions.Yes : TextMatchPositions.No;
        }

        int max = (emitLeft, emitRight) switch
        {
            (true, true) => left.Count + right.Count,
            (true, false) => left.Count,
            (false, true) => right.Count,
            _ => Math.Min(left.Count, right.Count),
        };
        int[]? output = null;
        int count = 0, li = 0, ri = 0;
        while (merge.Read(li < left.Count ? left[li] : 0, ri < right.Count ? right[ri] : 0,
            out bool takeLeft, out bool takeRight, out int point))
        {
            if (takeLeft) { li++; }
            if (takeRight) { ri++; }
            if (point == 0) { continue; }
            if (!positions) { return TextMatchPositions.Yes; }
            (output ??= new int[max])[count++] = point;
        }

        return TextMatchPositions.FromPoints(output.AsMemory(0, count), complement, width);
    }

    private static bool CombineAt(bool union, bool left, bool right) => union ? left || right : left && right;

    private readonly struct PositionMerge
    {
        private readonly int _leftOffset, _rightOffset;
        private readonly bool _emitLeft, _emitRight, _emitBoth;

        internal PositionMerge(int leftOffset, int rightOffset, bool emitLeft, bool emitRight, bool emitBoth)
        {
            _leftOffset = leftOffset;
            _rightOffset = rightOffset;
            _emitLeft = emitLeft;
            _emitRight = emitRight;
            _emitBoth = emitBoth;
        }

        // Zero denotes an exhausted input or a step with no emitted endpoint.
        internal bool Read(int left, int right, out bool takeLeft, out bool takeRight, out int point)
        {
            takeLeft = takeRight = false;
            point = 0;
            if (left == 0 && (right == 0 || !_emitRight) || right == 0 && !_emitLeft)
            {
                return false;
            }

            // PostgreSQL extracts the low fourteen bits from WordEntryPos before shifting.
            int lp = left == 0 ? int.MaxValue : (left & TextVector.MaxPosition) + _leftOffset;
            int rp = right == 0 ? int.MaxValue : (right & TextVector.MaxPosition) + _rightOffset;
            takeLeft = left != 0 && lp <= rp;
            takeRight = right != 0 && rp <= lp;
            bool emit = lp == rp ? _emitBoth : lp < rp ? _emitLeft : _emitRight;
            int endpoint = Math.Min(lp, rp);
            if (emit && endpoint > 0) { point = endpoint; }
            return true;
        }
    }

    // A child supplies either a slice of an operand buffer or the current head
    // of a merge. A merge consumes its selected heads only when its parent asks
    // for another point. Each operator thus retains one endpoint, even for
    // re-used subtrees, large prefix unions and shifts wrapping at fourteen bits.
    private sealed class CoverCursors
    {
        private readonly Cursor[] _slots;
        private readonly int[] _path;
        private int _used;

        internal CoverCursors(int joins, int depth)
        {
            _slots = new Cursor[joins];
            _path = new int[depth];
        }

        internal void Reset() => _used = 0;

        internal int Open(PositionMerge merge, TextMatchPositions left, TextMatchPositions right)
        {
            int slot = _used++;
            _slots[slot] = new Cursor(merge, left, right);
            Advance(slot);
            return _slots[slot].Point == 0 ? 0 : slot + 1;
        }

        private void Advance(int slot)
        {
            int depth = 1;
            _path[0] = slot;
            while (depth > 0)
            {
                ref Cursor cursor = ref _slots[_path[depth - 1]];
                if (cursor.TakeLeft)
                {
                    cursor.TakeLeft = false;
                    if (cursor.Left.Cursor != 0) { _path[depth++] = cursor.Left.Cursor - 1; continue; }
                    cursor.LeftIndex++;
                }
                if (cursor.TakeRight)
                {
                    cursor.TakeRight = false;
                    if (cursor.Right.Cursor != 0) { _path[depth++] = cursor.Right.Cursor - 1; continue; }
                    cursor.RightIndex++;
                }

                int left = Head(cursor.Left, cursor.LeftIndex);
                int right = Head(cursor.Right, cursor.RightIndex);
                bool haveInput = cursor.Merge.Read(left, right, out cursor.TakeLeft, out cursor.TakeRight, out cursor.Point);
                if (!haveInput || cursor.Point != 0) { depth--; }
            }
        }

        private int Head(TextMatchPositions input, int index)
        {
            if (input.Cursor != 0) { return _slots[input.Cursor - 1].Point; }
            return index < input.Count ? input[index] : 0;
        }

        private struct Cursor
        {
            internal Cursor(PositionMerge merge, TextMatchPositions left, TextMatchPositions right)
            {
                Merge = merge;
                Left = left;
                Right = right;
            }

            internal readonly PositionMerge Merge;
            internal readonly TextMatchPositions Left, Right;
            internal int LeftIndex, RightIndex, Point;
            internal bool TakeLeft, TakeRight;
        }
    }

    private readonly struct Frame
    {
        internal Frame(TextQueryNode node, bool positions)
        {
            Node = node;
            Positions = positions;
        }

        internal Frame(TextQueryNode node, bool positions, TextMatchPositions left) : this(node, positions)
        {
            HasLeft = true;
            Left = left;
        }

        internal TextQueryNode Node { get; }
        internal bool Positions { get; }
        internal bool HasLeft { get; }
        internal TextMatchPositions Left { get; }
    }
}
