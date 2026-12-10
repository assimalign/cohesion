// Frequency, distance and normalization calculations follow PostgreSQL REL_17_11 src/backend/utils/adt/tsrank.c.
// The PostgreSQL licence is in docs/POSTGRESQL_LICENSE.txt.
using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Types.Text.Internal;

// The float stores in tsrank.c are significant. Only transcendental operations,
// the product of complements, and the inverse-square normalizer use doubles in ts_rank.
internal static class TextRanking
{
    internal static ReadOnlySpan<float> DefaultWeights => [0.1f, 0.2f, 0.4f, 1f];

    internal static float Rank(TextVector vector, TextQueryNode root, ReadOnlySpan<float> weights, TextRankNormalization normalization)
    {
        Span<float> scales = stackalloc float[4];
        GetWeights(weights, scales);
        if (vector.Lexemes.Count == 0 || root.Kind == TextQueryKind.Empty)
        {
            return 0;
        }

        float score = 0;
        var groups = new Stack<TextQueryNode>();
        var operands = new List<TextQueryNode>();
        groups.Push(root);
        while (groups.TryPop(out TextQueryNode? group))
        {
            CollectOperands(vector, group, groups, operands);
            while (group.Kind == TextQueryKind.Optional)
            {
                group = group.Left!;
            }

            if (operands.Count == 0)
            {
                continue;
            }

            SortAndDeduplicate(operands);
            score += operands.Count > 1 && group.Kind is TextQueryKind.And or TextQueryKind.Phrase
                ? ScoreDistances(vector, operands, scales)
                : ScoreFrequency(vector, operands, scales);
        }

        if ((normalization & (TextRankNormalization.LogDocumentLength | TextRankNormalization.DocumentLength)) != 0)
        {
            int length = CountWords(vector);
            if ((normalization & TextRankNormalization.LogDocumentLength) != 0) { score = (float)(score / (Math.Log(length + 1d) / Math.Log(2d))); }
            if ((normalization & TextRankNormalization.DocumentLength) != 0) { score /= length; }
        }

        if ((normalization & TextRankNormalization.UniqueWordCount) != 0) { score /= vector.Lexemes.Count; }
        if ((normalization & TextRankNormalization.LogUniqueWordCount) != 0) { score = (float)(score / (Math.Log(vector.Lexemes.Count + 1d) / Math.Log(2d))); }
        if ((normalization & TextRankNormalization.RankPlusOne) != 0) { score /= score + 1f; }
        return score;
    }

    internal static float RankCoverDensity(TextVector vector, TextQueryNode root, ReadOnlySpan<float> weights, TextRankNormalization normalization)
    {
        Span<float> scales = stackalloc float[4];
        GetWeights(weights, scales);
        if (vector.Lexemes.Count == 0 || root.Kind == TextQueryKind.Empty)
        {
            return 0;
        }

        double score = 0, inverseDistances = 0;
        int extentCount = 0;
        double[] inverse = [1d / scales[0], 1d / scales[1], 1d / scales[2], 1d / scales[3]];
        var groups = new Stack<TextQueryNode>();
        var operands = new List<TextQueryNode>();
        groups.Push(root);
        while (groups.TryPop(out TextQueryNode? group))
        {
            CollectOperands(vector, group, groups, operands, streamPositions: true);
            score += TextRankCovers.Score(vector, group, operands, inverse, ref extentCount, ref inverseDistances);
        }

        if ((normalization & (TextRankNormalization.LogDocumentLength | TextRankNormalization.DocumentLength)) != 0)
        {
            int length = CountWords(vector);
            if ((normalization & TextRankNormalization.LogDocumentLength) != 0) { score /= Math.Log(length + 1d); }
            if ((normalization & TextRankNormalization.DocumentLength) != 0) { score /= length; }
        }

        if ((normalization & TextRankNormalization.MeanHarmonicExtentDistance) != 0 && inverseDistances > 0) { score /= extentCount / inverseDistances; }
        if ((normalization & TextRankNormalization.UniqueWordCount) != 0) { score /= vector.Lexemes.Count; }
        if ((normalization & TextRankNormalization.LogUniqueWordCount) != 0) { score /= Math.Log(vector.Lexemes.Count + 1d) / Math.Log(2d); }
        if ((normalization & TextRankNormalization.RankPlusOne) != 0) { score /= score + 1d; }
        return (float)score;
    }

    private static void GetWeights(ReadOnlySpan<float> weights, Span<float> scales)
    {
        if (weights.Length < scales.Length) { throw TextException.InvalidWeights(); }
        for (int i = 0; i < scales.Length; i++)
        {
            float value = weights[i];
            if (value > 1f) { throw TextException.InvalidWeights(); }
            scales[i] = value >= 0f ? value : DefaultWeights[i];
        }
    }

    private static int CountWords(TextVector vector)
    {
        int count = 0;
        for (int i = 0; i < vector.Lexemes.Count; i++)
        {
            count += Math.Max(1, vector.Lexemes[i].Positions.Count);
        }

        return count;
    }

    // Visit right operands first, matching the stored order of PostgreSQL QueryItems.
    // A Lucene optional branch earns its own score when it matches the document.
    private static void CollectOperands(TextVector vector, TextQueryNode root,
        Stack<TextQueryNode> groups, List<TextQueryNode> operands, bool streamPositions = false)
    {
        operands.Clear();
        var pending = new Stack<TextQueryNode>();
        pending.Push(root);
        while (pending.TryPop(out TextQueryNode? current))
        {
            if (current.Kind == TextQueryKind.Operand)
            {
                operands.Add(current);
                continue;
            }

            if (current.Left is { } left) { pending.Push(left); }
            if (current.Right is not { } right) { continue; }
            if (current.Kind != TextQueryKind.Optional) { pending.Push(right); }
            else if (TextQueryMatcher.Matches(vector, right, streamPositions)) { groups.Push(right); }
        }
    }

    private static void SortAndDeduplicate(List<TextQueryNode> operands)
    {
        if (operands.Count < 2) { return; }
        TextRankOperandSort.Sort(operands);
        int count = 1;
        for (int i = 1; i < operands.Count; i++)
        {
            if (operands[i].Text != operands[count - 1].Text)
            {
                operands[count++] = operands[i];
            }
        }

        operands.RemoveRange(count, operands.Count - count);
    }

    private static float ScoreFrequency(TextVector vector, List<TextQueryNode> operands, ReadOnlySpan<float> scales)
    {
        float score = 0;
        foreach (TextQueryNode operand in operands)
        {
            string term = operand.Text!;
            for (int i = TextQueryMatcher.FindFirst(vector, term); i < vector.Lexemes.Count; i++)
            {
                TextLexeme lexeme = vector.Lexemes[i];
                if (!TextQueryMatcher.MatchesTerm(lexeme.Text, term, operand.IsPrefix)) { break; }
                IReadOnlyList<TextPosition> positions = lexeme.Positions;
                float weightedSum = 0, peak = -1;
                int peakDivisor = 1;
                for (int j = 0; j < Math.Max(1, positions.Count); j++)
                {
                    float weight = positions.Count == 0 ? scales[0] : scales[(int)positions[j].Weight];
                    int divisor = (j + 1) * (j + 1);
                    weightedSum += weight / divisor;
                    if (weight > peak)
                    {
                        peak = weight;
                        peakDivisor = divisor;
                    }
                }

                score = (float)(score + (peak + weightedSum - peak / peakDivisor) / 1.64493406685d);
            }
        }

        return score / operands.Count;
    }

    private static float ScoreDistances(TextVector vector, List<TextQueryNode> operands, ReadOnlySpan<float> scales)
    {
        float score = -1;
        var previous = new List<TextLexeme>();
        foreach (TextQueryNode operand in operands)
        {
            string term = operand.Text!;
            TextLexeme? last = null;
            for (int i = TextQueryMatcher.FindFirst(vector, term); i < vector.Lexemes.Count; i++)
            {
                TextLexeme lexeme = vector.Lexemes[i];
                if (!TextQueryMatcher.MatchesTerm(lexeme.Text, term, operand.IsPrefix)) { break; }
                foreach (TextLexeme prior in previous)
                {
                    score = AccumulatePairs(score, lexeme.Positions, prior.Positions, scales);
                }

                last = lexeme;
            }

            // A prefix compares each hit to prior operands, but PostgreSQL retains
            // only its last lexeme for pairing with following operands.
            if (last is not null) { previous.Add(last); }
        }

        return score < 0 ? 1e-20f : score;
    }

    private static float AccumulatePairs(float score, IReadOnlyList<TextPosition> left,
        IReadOnlyList<TextPosition> right, ReadOnlySpan<float> scales)
    {
        bool missing = left.Count == 0 || right.Count == 0;
        var stripped = TextPosition.Create(TextVector.MaxPosition);
        for (int i = 0; i < Math.Max(1, left.Count); i++)
        {
            TextPosition a = left.Count == 0 ? stripped : left[i];
            for (int j = 0; j < Math.Max(1, right.Count); j++)
            {
                TextPosition b = right.Count == 0 ? stripped : right[j];
                int distance = Math.Abs(a.Position - b.Position);
                if (distance == 0 && !missing) { continue; }
                float decay = distance is 0 or > 100 ? 1e-30f
                    : (float)(1d / (1.005d + 0.05d * Math.Exp(distance / 1.5d - 2d)));
                float pair = (float)Math.Sqrt(scales[(int)a.Weight] * scales[(int)b.Weight] * decay);
                score = score < 0 ? pair : (float)(1d - (1d - score) * (1d - pair));
            }
        }

        return score;
    }
}
