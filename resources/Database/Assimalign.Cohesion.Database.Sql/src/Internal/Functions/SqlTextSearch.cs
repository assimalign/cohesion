using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// The SQL boundary owns PostgreSQL's vector input and output syntax. All analysis,
// lexeme merging, query parsing, matching and scoring belong to Types.Text.
internal static class SqlTextSearch
{
    internal static SqlCatalogAnalyzer Describe(string name)
    {
        var descriptor = Analyzer(name).Descriptor;
        return new SqlCatalogAnalyzer(descriptor.Name, descriptor.Version, descriptor.FoldAccents);
    }

    internal static void VerifyAnalyzer(SqlCatalogAnalyzer stored)
    {
        try
        {
            TextAnalyzer.Create(TextAnalyzerDescriptor.Create(stored.Name, stored.Version, stored.FoldAccents));
        }
        catch (TextException error) { throw new SqlCatalogException("CS06062", ErrorMessages.TextAnalyzerVersion, error); }
    }

    internal static TextAnalyzer Analyzer(string name)
    {
        if (name.Equals("english", StringComparison.OrdinalIgnoreCase)) { return TextAnalyzer.English; }
        if (name.Equals("simple", StringComparison.OrdinalIgnoreCase)) { return TextAnalyzer.Simple; }
        throw new SqlPlanningException("CS05101", ErrorMessages.TextConfigUnknown);
    }

    internal static SqlPlanningException Translate(TextException error) => new(error.Code switch
    {
        TextErrorCode.InvalidQueryDistance or TextErrorCode.InvalidRankWeights => "CS05105",
        TextErrorCode.QueryTooLarge or TextErrorCode.VectorTooLarge => "CS05106",
        TextErrorCode.QueryTooDeep => "CS05107",
        _ => "CS05104",
    }, error.Message, innerException: error);

    // Direct function catalog calls take the same rendered values as the wire.
    internal static object Invoke(string name, scoped in SqlArguments args)
    {
        try
        {
            if (name is "TS_RANK" or "TS_RANK_CD")
            {
                var weights = args[0].ToObject() as SqlArray;
                int first = weights is null ? 0 : 1;
                return Rank(name == "TS_RANK_CD", ParseVector(args.GetString(first)), TextQuery.ParseCanonical(args.GetString(first + 1)),
                    weights, args.Count == first + 2 ? 0 : args.GetInt32(first + 2));
            }
            var analyzer = args.Count == 1 ? TextAnalyzer.English : Analyzer(args.GetString(0));
            var result = Construct(name, analyzer, args.GetString(args.Count - 1));
            return result is TextVector vector ? Render(vector) : result.ToString()!;
        }
        catch (TextException error) { throw Translate(error); }
    }

    internal static object Construct(string name, TextAnalyzer analyzer, string text)
        => name switch
        {
            "TSVECTOR" => ParseVector(text),
            "TSQUERY" => TextQuery.ParseLiteral(text),
            "TO_TSVECTOR" => analyzer.Analyze(text),
            "TO_TSQUERY" => TextQuery.Parse(analyzer, text),
            "PLAINTO_TSQUERY" => TextQuery.ParsePlain(analyzer, text),
            "PHRASETO_TSQUERY" => TextQuery.ParsePhrase(analyzer, text),
            "WEBSEARCH_TO_TSQUERY" => TextQuery.ParseWeb(analyzer, text),
            _ => throw new SqlPlanningException("CS01006", ErrorMessages.TextOperandInvalid),
        };

    internal static string Render(TextVector vector)
    {
        var result = new StringBuilder();
        foreach (var lexeme in vector.Lexemes)
        {
            if (result.Length != 0) { result.Append(' '); }
            result.Append('\'');
            foreach (char character in lexeme.Text)
            {
                if (character is '\'' or '\\') { result.Append(character); }
                result.Append(character);
            }
            result.Append('\'');
            char separator = ':';
            foreach (var position in lexeme.Positions)
            {
                result.Append(separator).Append(position.Position.ToString(CultureInfo.InvariantCulture));
                separator = ',';
                if (position.Weight != TextWeight.D) { result.Append((char)('D' - (int)position.Weight)); }
            }
        }
        return result.ToString();
    }

    internal static TextVector ParseVector(string text)
    {
        var words = new Dictionary<string, List<TextPosition>?>(StringComparer.Ordinal);
        int index = 0;
        var word = new StringBuilder();
        while (index < text.Length)
        {
            if (char.IsWhiteSpace(text[index])) { index++; continue; }
            word.Clear();
            bool quoted = text[index] == '\'';
            if (quoted) { index++; }
            while (index < text.Length)
            {
                char current = text[index];
                if (!quoted && (char.IsWhiteSpace(current) || current == ':')) { break; }
                index++;
                if (current == '\\')
                {
                    if (index == text.Length) { throw Syntax(); }
                    current = text[index++];
                }
                else if (quoted && current == '\'')
                {
                    if (index == text.Length || text[index] != '\'') { quoted = false; break; }
                    index++;
                }
                word.Append(current);
            }
            if (quoted || word.Length == 0) { throw Syntax(); }
            string term = word.ToString();
            if (Encoding.UTF8.GetByteCount(term) >= TextVector.MaxLexemeBytes)
            { throw new SqlPlanningException("CS05106", ErrorMessages.TextTermLimit); }
            words.TryGetValue(term, out var positions);
            if (index < text.Length && text[index] == ':')
            {
                positions ??= [];
                do
                {
                    index++;
                    int number = 0;
                    while (index < text.Length && char.IsAsciiDigit(text[index]))
                    { number = Math.Min(TextVector.MaxPosition, number * 10 + text[index++] - '0'); }
                    if (number == 0) { throw Syntax(); }
                    TextWeight weight = TextWeight.D;
                    while (weight == TextWeight.D && index < text.Length &&
                        char.ToUpperInvariant(text[index]) is (>= 'A' and <= 'D') or '*')
                    {
                        char suffix = char.ToUpperInvariant(text[index++]);
                        weight = suffix == '*' ? TextWeight.A : (TextWeight)('D' - suffix);
                    }
                    positions.Add(TextPosition.Create(number, weight));
                }
                while (index < text.Length && text[index] == ',');
                if (index < text.Length && !char.IsWhiteSpace(text[index])) { throw Syntax(); }
            }
            words[term] = positions;
        }
        var lexemes = new List<TextLexeme>(words.Count);
        foreach (var (term, positions) in words)
        {
            if (positions is { Count: > 1 } && (positions.Count > TextVector.MaxPositionsPerLexeme ||
                positions.Exists(static position => position.Position == TextVector.MaxPosition)))
            { TrimInputPositions(positions); }
            lexemes.Add(TextLexeme.Create(term, positions));
        }
        return TextVector.Create(lexemes);

        static SqlPlanningException Syntax() => new("CS05104", ErrorMessages.TextVectorSyntax);
    }

    // PostgreSQL stops merging after appending position 16,383 or the 256th
    // distinct position. A later, heavier duplicate at that boundary is lost.
    // The shared value builder would otherwise always take the heaviest one.
    private static void TrimInputPositions(List<TextPosition> positions)
    {
        SortPositions(positions, 0, positions.Count);
        int distinct = 1;
        for (int i = 1; i < positions.Count; i++)
        {
            if (positions[i - 1].Position != positions[i].Position) { distinct++; }
            if (distinct == TextVector.MaxPositionsPerLexeme || positions[i].Position == TextVector.MaxPosition)
            {
                positions.RemoveRange(i + 1, positions.Count - i - 1);
                return;
            }
        }
    }

    // At the terminal position the order of equal entries is observable.
    // Match the server's three-way partition and insertion-sort cutoff.
    private static void SortPositions(List<TextPosition> items, int start, int count)
    {
        while (count >= 7)
        {
            int end = start + count - 1;
            int i = start;
            while (i < end && items[i].Position <= items[i + 1].Position) { i++; }
            if (i == end) { return; }
            int middle = start + count / 2;
            int step = count / 8;
            int pivot = count == 7 ? middle : count <= 40 ? Median(start, middle, end)
                : Median(Median(start, start + step, start + 2 * step), Median(middle - step, middle, middle + step),
                    Median(end - 2 * step, end - step, end));
            Swap(start, pivot);
            int value = items[start].Position;
            int low = start + 1, left = low, high = end, right = high;
            while (true)
            {
                while (left <= right && items[left].Position <= value)
                {
                    if (items[left].Position == value) { Swap(left, low++); }
                    left++;
                }
                while (left <= right && items[right].Position >= value)
                {
                    if (items[right].Position == value) { Swap(right, high--); }
                    right--;
                }
                if (left > right) { break; }
                Swap(left++, right--);
            }
            int smaller = left - low, larger = high - right;
            int move = Math.Min(low - start, smaller);
            for (i = 0; i < move; i++) { Swap(start + i, left - move + i); }
            move = Math.Min(end - high, larger);
            for (i = 0; i < move; i++) { Swap(left + i, end + 1 - move + i); }
            if (smaller < larger)
            {
                SortPositions(items, start, smaller);
                start = end + 1 - larger;
                count = larger;
            }
            else
            {
                SortPositions(items, end + 1 - larger, larger);
                count = smaller;
            }
        }
        for (int i = start + 1; i < start + count; i++)
        {
            for (int j = i; j > start && items[j - 1].Position > items[j].Position; j--) { Swap(j, j - 1); }
        }

        void Swap(int a, int b) => (items[a], items[b]) = (items[b], items[a]);
        int Median(int a, int b, int c)
        {
            int x = items[a].Position, y = items[b].Position, z = items[c].Position;
            return x < y ? y < z ? b : x < z ? c : a : y > z ? b : x > z ? c : a;
        }
    }

    internal static TextQuery Combine(string op, TextQuery left, TextQuery right)
    {
        if (left.Root.Kind == TextQueryKind.Empty) { return right; }
        if (right.Root.Kind == TextQueryKind.Empty) { return left; }
        return TextQuery.Create(TextQueryNode.Create(op switch
        {
            "&&" => TextQueryKind.And,
            "||" => TextQueryKind.Or,
            _ => TextQueryKind.Phrase,
        }, left.Root, right.Root));
    }

    internal static float Rank(bool density, TextVector vector, TextQuery query, SqlArray? weights, int flags)
    {
        var normalization = (TextRankNormalization)flags;
        if (weights is null)
        { return density ? query.RankCoverDensity(vector, normalization) : query.Rank(vector, normalization); }
        var values = weights.Values;
        if (Array.IndexOf(values, null) >= 0) { throw new SqlPlanningException("CS05109", ErrorMessages.TextWeightsNull); }
        if (values.Length < 4) { throw new SqlPlanningException("CS05108", ErrorMessages.TextWeightsDimension); }
        Span<float> scales = stackalloc float[4];
        for (int i = 0; i < scales.Length; i++)
        { scales[i] = Convert.ToSingle(values[i], CultureInfo.InvariantCulture); }
        return density ? query.RankCoverDensity(vector, scales, normalization) : query.Rank(vector, scales, normalization);
    }
}
