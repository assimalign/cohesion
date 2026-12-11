// Cover search and density scoring follow PostgreSQL REL_17_11 src/backend/utils/adt/tsrank.c.
// The PostgreSQL licence is in docs/POSTGRESQL_LICENSE.txt.
using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Types.Text.Internal;

internal static class TextRankCovers
{
    internal static double Score(TextVector vector, TextQueryNode root, List<TextQueryNode> operands,
        double[] inverseWeights, ref int extentCount, ref double inverseDistances)
    {
        // A single document position can satisfy several different query operands.
        // Sort their associations, then consume equal (position, weight, lexeme)
        // entries in one step in either direction.
        var associations = new List<Occurrence>();
        var buffers = new Dictionary<TextQueryNode, OperandBuffer>(ReferenceEqualityComparer.Instance);
        foreach (TextQueryNode operand in operands)
        {
            if (buffers.ContainsKey(operand)) { continue; }
            var buffer = new OperandBuffer();
            buffers.Add(operand, buffer);
            int first = associations.Count;
            string term = operand.Text!;
            for (int i = TextQueryMatcher.FindFirst(vector, term); i < vector.Lexemes.Count; i++)
            {
                TextLexeme lexeme = vector.Lexemes[i];
                if (!TextQueryMatcher.MatchesTerm(lexeme.Text, term, operand.IsPrefix)) { break; }
                for (int j = 0; j < lexeme.Positions.Count; j++)
                {
                    TextPosition point = lexeme.Positions[j];
                    if (operand.Weights == 0 || ((int)operand.Weights & (1 << (int)point.Weight)) != 0)
                    {
                        associations.Add(new Occurrence(i, point, buffer));
                    }
                }
            }

            buffer.Points = new int[Math.Min(associations.Count - first, TextVector.MaxPosition)];
        }

        if (associations.Count == 0) { return 0; }
        associations.Sort(static (a, b) => a.CompareTo(b));
        var offsets = new List<int>(associations.Count + 1) { 0 };
        for (int i = 1; i < associations.Count; i++)
        {
            if (associations[i].CompareTo(associations[i - 1]) != 0) { offsets.Add(i); }
        }

        offsets.Add(associations.Count);
        bool descending = false;
        TextMatchPositions Lookup(TextQueryNode operand, bool positions)
        {
            OperandBuffer buffer = buffers[operand];
            if (buffer.Count == 0) { return TextMatchPositions.No; }
            if (!positions) { return TextMatchPositions.Yes; }
            int start = descending ? buffer.Points.Length - buffer.Count : 0;
            return TextMatchPositions.At(buffer.Points, start, buffer.Count);
        }

        Func<TextQueryNode, bool, TextMatchPositions> lookup = Lookup;
        var matcher = TextQueryMatcher.ForCover(root);
        var operandBuffers = buffers.Values;
        int start = 0, end = offsets.Count - 1;
        double score = 0, previousCenter = 0;
        while (start < end)
        {
            descending = false;
            foreach (OperandBuffer buffer in operandBuffers) { buffer.Count = 0; }
            int upper = start;
            while (upper < end)
            {
                AddPosition(associations, offsets, upper, descending);
                if (matcher.Execute(root, lookup)) { break; }
                upper++;
            }

            if (upper == end) { break; }
            descending = true;
            foreach (OperandBuffer buffer in operandBuffers) { buffer.Count = 0; }
            int lower = upper;
            while (lower >= start)
            {
                AddPosition(associations, offsets, lower, descending);
                if (matcher.Execute(root, lookup)) { break; }
                lower--;
            }

            if (lower < start)
            {
                start++;
                continue;
            }

            int lowerPosition = associations[offsets[lower]].Position;
            int upperPosition = associations[offsets[upper]].Position;
            int width = upper - lower;
            int noise = upperPosition - lowerPosition - width;
            if (noise < 0) { noise = width / 2; }
            double inverseSum = 0;
            for (int i = lower; i <= upper; i++)
            {
                inverseSum += inverseWeights[(int)associations[offsets[i]].Weight];
            }

            score += ((width + 1) / inverseSum) / (1 + noise);
            double center = (upperPosition + lowerPosition) / 2d;
            if (previousCenter > 0 && center > previousCenter) { inverseDistances += 1d / (center - previousCenter); }
            previousCenter = center;
            extentCount++;
            start = lower + 1;
        }

        return score;
    }

    private static void AddPosition(List<Occurrence> associations, List<int> offsets, int index, bool descending)
    {
        for (int i = offsets[index]; i < offsets[index + 1]; i++)
        {
            Occurrence hit = associations[i];
            OperandBuffer buffer = hit.Buffer;
            int offset = descending ? buffer.Points.Length - 1 - buffer.Count : buffer.Count;
            int previous = descending ? offset + 1 : offset - 1;
            if (buffer.Count == 0 || buffer.Points[previous] != hit.Position)
            {
                buffer.Points[offset] = hit.Position;
                buffer.Count++;
            }
        }
    }

    private sealed class OperandBuffer
    {
        public int[] Points { get; set; } = [];
        public int Count { get; set; }
    }

    private readonly struct Occurrence
    {
        internal Occurrence(int index, TextPosition point, OperandBuffer buffer)
        {
            Index = index;
            Position = (ushort)point.Position;
            Weight = point.Weight;
            Buffer = buffer;
        }

        public OperandBuffer Buffer { get; }
        public int Index { get; }
        public ushort Position { get; }
        public TextWeight Weight { get; }

        internal int CompareTo(Occurrence other)
        {
            int result = Position.CompareTo(other.Position);
            if (result != 0) { return result; }
            result = ((int)Weight).CompareTo((int)other.Weight);
            return result != 0 ? result : Index.CompareTo(other.Index);
        }
    }
}
