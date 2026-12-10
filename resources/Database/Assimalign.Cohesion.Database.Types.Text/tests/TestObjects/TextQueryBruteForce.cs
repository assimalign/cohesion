using System;
using System.Collections.Generic;
using System.Linq;

namespace Assimalign.Cohesion.Database.Types.Text.Tests;

// The generated corpus has vector positions 1..12 and at most 31 binary
// operators of distance 0..3. After endpoint 105, only complements can match.
// Enumerate every possible alignment, including matches beyond the document's
// ends. This reference uses no binary search, positional merge or sorted sets.
internal static class TextQueryBruteForce
{
    private const int EndpointLimit = 106;

    internal static bool Matches(TextVector vector, TextQueryNode node)
        => node.Kind switch
        {
            TextQueryKind.Empty => false,
            TextQueryKind.Operand => Candidates(vector, node).Any(l => l.Positions.Count == 0 || l.Positions.Any(p => Allows(node, p))),
            TextQueryKind.Not => !Matches(vector, node.Left!),
            TextQueryKind.And => Matches(vector, node.Left!) && Matches(vector, node.Right!),
            TextQueryKind.Or => Matches(vector, node.Left!) || Matches(vector, node.Right!),
            TextQueryKind.Optional => Matches(vector, node.Left!),
            _ => Positions(vector, node).Matches == true,
        };

    private static Assignments Positions(TextVector vector, TextQueryNode node)
    {
        if (node.Kind == TextQueryKind.Operand)
        {
            var possible = new List<int>();
            foreach (TextLexeme lexeme in Candidates(vector, node))
            {
                if (lexeme.Positions.Count == 0) { return Assignments.Unknown; }
                foreach (TextPosition point in lexeme.Positions)
                {
                    if (Allows(node, point)) { possible.Add(point.Position); }
                }
            }

            return Assignments.Enumerate(0, possible.Contains);
        }

        if (node.Kind == TextQueryKind.Empty) { return Assignments.None; }
        Assignments left = Positions(vector, node.Left!);
        if (node.Kind == TextQueryKind.Optional) { return left; }
        if (node.Kind == TextQueryKind.Not)
        {
            return left.Matches is null ? Assignments.Unknown : Assignments.Enumerate(left.Width, end => !left.At(end));
        }

        Assignments right = Positions(vector, node.Right!);
        bool union = node.Kind == TextQueryKind.Or;
        if (union ? left.Matches == false && right.Matches == false : left.Matches == false || right.Matches == false)
        {
            return Assignments.None;
        }

        if (left.Matches is null || right.Matches is null) { return Assignments.Unknown; }
        if (node.Kind == TextQueryKind.Phrase)
        {
            // Try each right-hand endpoint. Its start and the distance uniquely
            // determine the endpoint for the left-hand assignment.
            int offset = node.Distance + right.Width;
            return Assignments.Enumerate(left.Width + offset, end => right.At(end) && left.At(end - offset));
        }

        int lw = left.Matches == true ? left.Width : 0, rw = right.Matches == true ? right.Width : 0;
        int width = Math.Max(lw, rw);
        return Assignments.Enumerate(width, end =>
        {
            int start = end - width;
            return union ? left.At(start + lw) || right.At(start + rw) : left.At(start + lw) && right.At(start + rw);
        });
    }

    private static IEnumerable<TextLexeme> Candidates(TextVector vector, TextQueryNode node)
        => vector.Lexemes.Where(l => l.Text == node.Text || node.IsPrefix && l.Text.StartsWith(node.Text!, StringComparison.Ordinal));

    private static bool Allows(TextQueryNode node, TextPosition position)
        => node.Weights == 0 || ((int)node.Weights & (1 << (int)position.Weight)) != 0;

    private sealed class Assignments
    {
        private readonly bool[] _at;

        private Assignments(int width, bool? matches, bool[] at)
        {
            Width = width;
            Matches = matches;
            _at = at;
        }

        internal static Assignments None { get; } = new(0, false, []);
        internal static Assignments Unknown { get; } = new(0, null, []);
        internal int Width { get; }
        internal bool? Matches { get; }

        internal bool At(int position) => _at.Length > 0 && _at[Math.Clamp(position, 0, EndpointLimit)];

        internal static Assignments Enumerate(int width, Func<int, bool> accepts)
        {
            var at = new bool[EndpointLimit + 1];
            bool matched = false;
            for (int end = 0; end <= EndpointLimit; end++)
            {
                at[end] = accepts(end);
                matched |= at[end];
            }

            return new Assignments(width, matched, at);
        }
    }
}
