// Query tokenization follows PostgreSQL REL_17_11 src/backend/utils/adt/tsquery.c and tsvector_parser.c.
// Operand analysis and stop-word repair follow src/backend/tsearch/to_tsany.c and src/backend/utils/adt/tsquery_cleanup.c.
// The PostgreSQL licence is in docs/POSTGRESQL_LICENSE.txt.
using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Database.Types.Text.Internal;

internal static class TextQueryParser
{
    internal static TextQueryNode Operator(TextAnalyzer analyzer, string text) => Parse(analyzer, text, false, false);

    internal static TextQueryNode Literal(string text) => Parse(null, text, false, false);

    internal static TextQueryNode Canonical(string text) => Parse(null, text, false, true);

    internal static TextQueryNode Web(TextAnalyzer analyzer, string text) => Parse(analyzer, text, true, false);

    internal static TextQueryNode Plain(TextAnalyzer analyzer, string text) => Document(analyzer, text, TextQueryKind.And);

    internal static TextQueryNode Phrase(TextAnalyzer analyzer, string text) => Document(analyzer, text, TextQueryKind.Phrase);

    internal static TextQueryNode Document(TextAnalyzer analyzer, string text, TextQueryKind join)
    {
        ArgumentNullException.ThrowIfNull(analyzer);
        ArgumentNullException.ThrowIfNull(text);
        int bytes = 0;
        return Analyze(analyzer, text, join, TextWeightMask.None, false, 0, ref bytes);
    }

    // One morph can yield several lexical positions. Discard leading/trailing
    // holes within the morph, count holes between positions, and join all words
    // sharing one position with AND (including position saturation).
    private static TextQueryNode Analyze(TextAnalyzer analyzer, ReadOnlySpan<char> text, TextQueryKind join,
        TextWeightMask weights, bool prefix, int start, ref int bytes)
    {
        TextQueryNode? chain = null, group = null;
        int offset = 0, position = 0, groupPosition = 0, previousPosition = 0;
        while (TextAnalysis.Next(analyzer.Descriptor, text, ref offset, ref position, out string lexeme))
        {
            var operand = Operand(lexeme, weights, prefix, start, ref bytes);
            if (position == groupPosition)
            {
                group = TextQueryNode.Create(TextQueryKind.And, group!, operand);
            }
            else
            {
                if (group is not null)
                {
                    chain = AppendGroup(chain, group, join, groupPosition - previousPosition);
                }

                previousPosition = groupPosition;
                groupPosition = position;
                group = operand;
            }
        }

        if (group is null)
        {
            return TextQueryNode.Empty;
        }

        return AppendGroup(chain, group, join, groupPosition - previousPosition);
    }

    private static TextQueryNode AppendGroup(TextQueryNode? chain, TextQueryNode group, TextQueryKind join, int gap)
        => chain is null ? group : TextQueryNode.Create(join, chain, group, join == TextQueryKind.Phrase ? gap : 1);

    private static TextQueryNode Operand(string lexeme, TextWeightMask weights, bool prefix, int start, ref int bytes)
    {
        int length = TextValidation.Utf8Length(lexeme);
        // REL_17_11 tsquery.c tests the start offset, before appending this operand and its terminator.
        if (bytes >= TextQuery.OperandOffsetLimit || length > TextQuery.MaxOperandBytes)
        {
            throw TextException.TooLarge(start);
        }

        bytes += length + 1;
        return TextQueryNode.Create(lexeme, weights, prefix);
    }

    private static TextQueryNode Parse(TextAnalyzer? analyzer, string text, bool web, bool canonical)
    {
        ArgumentNullException.ThrowIfNull(text);
        var operators = new Stack<(TextQueryKind Kind, int Distance)>();
        var values = new Stack<Part>();
        int offset = 0, bytes = 0, nesting = 0;
        bool expectingOperand = true;

        while (offset < text.Length)
        {
            char c = text[offset];
            if (char.IsWhiteSpace(c) || (web && IsOperator(c)))
            {
                offset++;
                continue;
            }

            if (expectingOperand)
            {
                if ((web && c == '-') || (!web && c == '!') || (!web && c == '('))
                {
                    if (++nesting > TextQuery.MaxNesting)
                    {
                        throw TextException.TooDeep(offset);
                    }

                    operators.Push((c == '(' ? TextQueryKind.Empty : TextQueryKind.Not, 0));
                    offset++;
                    continue;
                }

                if (!web && (IsOperator(c) || c == ':'))
                {
                    throw TextException.Syntax(offset);
                }

                int start = offset;
                ReadOnlySpan<char> raw = ReadOperand(text, ref offset, web);
                TextWeightMask weights = TextWeightMask.None;
                bool prefix = false;
                if (!web)
                {
                    (weights, prefix) = ReadModifiers(text, ref offset);
                }

                TextQueryNode node = analyzer is null
                    ? Operand(raw.ToString(), weights, prefix, start, ref bytes)
                    : Analyze(analyzer, raw, TextQueryKind.Phrase, weights, prefix, start, ref bytes);
                values.Push(new Part(node));
                expectingOperand = false;
                continue;
            }

            if (!web && c == ')')
            {
                while (operators.TryPeek(out var pending) && pending.Kind != TextQueryKind.Empty)
                {
                    Reduce(operators.Pop(), values, ref nesting);
                }

                if (!operators.TryPop(out _))
                {
                    throw TextException.Syntax(offset);
                }

                nesting--;
                offset++;
                continue;
            }

            TextQueryKind kind;
            int distance = 1;
            if (web)
            {
                if (IsWebOr(text, offset))
                {
                    offset += 2;
                    kind = TextQueryKind.Or;
                }
                else
                {
                    kind = TextQueryKind.And;
                }
            }
            else if (c == '&' || c == '|')
            {
                offset++;
                kind = c == '&' ? TextQueryKind.And : TextQueryKind.Or;
            }
            else if (canonical && text.AsSpan(offset).StartsWith("<?>", StringComparison.Ordinal))
            {
                offset += 3;
                kind = TextQueryKind.Optional;
            }
            else if (c == '<')
            {
                distance = ReadDistance(text, ref offset, canonical);
                kind = TextQueryKind.Phrase;
            }
            else
            {
                throw TextException.Syntax(offset);
            }

            while (operators.TryPeek(out var top) && top.Kind != TextQueryKind.Empty && Priority(top.Kind) >= Priority(kind))
            {
                Reduce(operators.Pop(), values, ref nesting);
            }

            operators.Push((kind, distance));
            expectingOperand = true;
        }

        if (expectingOperand)
        {
            if (operators.Count == 0)
            {
                return TextQueryNode.Empty;
            }

            if (!web)
            {
                throw TextException.Syntax(offset);
            }

            values.Push(new Part(TextQueryNode.Empty));
        }

        while (operators.TryPop(out var op))
        {
            if (op.Kind == TextQueryKind.Empty)
            {
                throw TextException.Syntax(offset);
            }

            Reduce(op, values, ref nesting);
        }

        return values.Pop().Node;
    }

    private static int Priority(TextQueryKind kind) => kind switch
    {
        TextQueryKind.Not => 4,
        TextQueryKind.Phrase => 3,
        TextQueryKind.And => 2,
        TextQueryKind.Or => 1,
        _ => 0
    };

    private static bool IsOperator(char value) => value is '(' or ')' or '!' or '&' or '|' or '<';

    private static (TextWeightMask Weights, bool Prefix) ReadModifiers(string text, ref int offset)
    {
        TextWeightMask weights = TextWeightMask.None;
        bool prefix = false;
        if (offset < text.Length && text[offset] == ':')
        {
            offset++;
            while (offset < text.Length)
            {
                switch (text[offset])
                {
                    case 'a': case 'A': weights |= TextWeightMask.A; break;
                    case 'b': case 'B': weights |= TextWeightMask.B; break;
                    case 'c': case 'C': weights |= TextWeightMask.C; break;
                    case 'd': case 'D': weights |= TextWeightMask.D; break;
                    case '*': prefix = true; break;
                    default: return (weights, prefix);
                }

                offset++;
            }
        }

        return (weights, prefix);
    }

    private static bool IsWebOr(string text, int start)
    {
        if (!text.AsSpan(start).StartsWith("or", StringComparison.OrdinalIgnoreCase) || text.Length - start <= 2)
        {
            return false;
        }

        int separator = start + 2;
        if (text[separator] is '-' or '_' || !Rune.TryGetRuneAt(text, separator, out var rune)
            || TextUnicodeData.IsLetterOrDigit(rune.Value))
        {
            return false;
        }

        // PostgreSQL requires something after the separator before "OR" is an operator.
        int lookahead = separator + rune.Utf16SequenceLength;
        while (lookahead < text.Length && char.IsWhiteSpace(text[lookahead]))
        {
            lookahead++;
        }

        return lookahead < text.Length;
    }

    private static ReadOnlySpan<char> ReadOperand(string text, ref int offset, bool web)
    {
        bool quoted = web ? text[offset] == '"' : text[offset] == '\'';
        int start = quoted ? ++offset : offset;
        int copyFrom = start;
        StringBuilder? decoded = null;
        while (offset < text.Length)
        {
            char c = text[offset];
            if (quoted && c == (web ? '"' : '\''))
            {
                if (web || offset + 1 == text.Length || text[offset + 1] != '\'')
                {
                    if (!web && offset == start)
                    {
                        throw TextException.Syntax(offset);
                    }

                    break;
                }
            }
            else if (!quoted && (IsOperator(c) || char.IsWhiteSpace(c) || (web && c == '"') || (offset != start && c == ':')))
            {
                break;
            }
            else if (web || c != '\\')
            {
                offset++;
                continue;
            }

            decoded ??= new StringBuilder();
            decoded.Append(text.AsSpan(copyFrom, offset - copyFrom));
            if (++offset == text.Length)
            {
                throw TextException.Syntax(offset - 1);
            }

            copyFrom = offset++;
        }

        int end = offset;
        if (quoted)
        {
            if (offset < text.Length)
            {
                offset++;
            }
            else if (!web)
            {
                throw TextException.Syntax(offset);
            }
        }

        return decoded is null ? text.AsSpan(start, end - start)
            : decoded.Append(text.AsSpan(copyFrom, end - copyFrom)).ToString().AsSpan();
    }

    private static int ReadDistance(string text, ref int offset, bool canonical)
    {
        int start = offset++;
        if (text.AsSpan(offset).StartsWith("->", StringComparison.Ordinal))
        {
            offset += 2;
            return 1;
        }

        bool negative = canonical && offset < text.Length && text[offset] == '-';
        if (negative)
        {
            offset++;
        }

        if (offset == text.Length || !char.IsAsciiDigit(text[offset]))
        {
            throw TextException.Syntax(start);
        }

        int maximum = canonical ? (negative ? -(int)short.MinValue : short.MaxValue) : TextQuery.MaxDistance;
        int distance = 0;
        while (offset < text.Length && char.IsAsciiDigit(text[offset]))
        {
            distance = 10 * distance + (text[offset++] - '0');
            if (distance > maximum)
            {
                throw TextException.InvalidDistance(start);
            }
        }

        if (offset == text.Length || text[offset++] != '>')
        {
            throw TextException.Syntax(start);
        }

        return negative ? -distance : distance;
    }

    private static void Reduce((TextQueryKind Kind, int Distance) op, Stack<Part> values, ref int nesting)
    {
        Part right = values.Pop();
        if (op.Kind == TextQueryKind.Not)
        {
            nesting--;
            values.Push(right.IsEmpty ? right : new Part(TextQueryNode.Create(op.Kind, right.Node), right.Before, right.After));
            return;
        }

        Part left = values.Pop();
        if (op.Kind == TextQueryKind.Phrase)
        {
            // Like clean_stopword_intree, each removed edge contributes its width
            // once. Live phrase operators absorb the facing edges of their children.
            int gap = left.After + op.Distance + right.Before;
            Part result;
            if (left.IsEmpty && right.IsEmpty)
            {
                result = new Part(TextQueryNode.Empty, gap, gap);
            }
            else if (left.IsEmpty)
            {
                result = new Part(right.Node, gap, right.After);
            }
            else if (right.IsEmpty)
            {
                result = new Part(left.Node, left.Before, gap);
            }
            else
            {
                result = new Part(TextQueryNode.PhraseAfterCleanup(left.Node, right.Node, unchecked((short)gap)), left.Before, right.After);
            }

            values.Push(result);
        }
        else if (left.IsEmpty && right.IsEmpty)
        {
            int width = Math.Max(left.Before, right.Before);
            values.Push(new Part(TextQueryNode.Empty, width, width));
        }
        else
        {
            values.Push(left.IsEmpty ? right : right.IsEmpty ? left : new Part(TextQueryNode.Create(op.Kind, left.Node, right.Node)));
        }
    }

    private readonly struct Part
    {
        internal Part(TextQueryNode node, int before = 0, int after = 0)
        {
            Node = node;
            Before = before;
            After = after;
        }

        internal TextQueryNode Node { get; }
        internal bool IsEmpty => Node.Kind == TextQueryKind.Empty;
        internal int Before { get; }
        internal int After { get; }
    }
}
