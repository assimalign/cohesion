using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Assimalign.Cohesion.Database.Types.Text.Tests;

internal static class QueryDepartureCases
{
    internal static string? Expected(string id, string function, bool english, string input)
    {
        if (!IsDeparture(id, function))
        {
            return null;
        }

        var analyzer = english ? TextAnalyzer.English : TextAnalyzer.Simple;
        if (function != "websearch_to_tsquery")
        {
            // The departure capture passes each complete analysis example to the
            // operator reader as one quoted operand. Undo the fixture's quoting.
            if (function == "to_tsquery")
            {
                input = input[1..^1].Replace("''", "'", StringComparison.Ordinal)
                    .Replace(@"\\", @"\", StringComparison.Ordinal);
            }

            return Join(analyzer.Analyze(input), function != "plainto_tsquery");
        }

        // Among these specific inputs the only extra web operand boundaries are
        // the colon of the URL and the operator characters in the markup example.
        char[] separators = id switch
        {
            "url" => [' ', ':'],
            "xml" => [' ', '<', '&'],
            _ => [' ']
        };
        var clauses = new List<string>();
        foreach (string word in input.Split(separators, StringSplitOptions.RemoveEmptyEntries))
        {
            bool negative = word[0] == '-';
            string phrase = Join(analyzer.Analyze(negative ? word[1..] : word), true);
            if (phrase.Length > 0)
            {
                clauses.Add(negative ? "!" + phrase : phrase);
            }
        }

        return string.Join(" & ", clauses);
    }

    private static bool IsDeparture(string id, string function) => id switch
    {
        "negative-distance" => function is "plainto_tsquery" or "phraseto_tsquery",
        "nondecimal-distance" => function != "to_tsquery",
        "url" or "email" or "host" or "path" or "hyphen" or "numbers" or "xml" or "separators"
            or "multilingual" or "marks-and-folding" or "long-s-stop" or "micro" or "cherokee"
            or "leading-alphabetic-mark" or "leading-mark-word" or "spacing-mark" or "unicode17" => true,
        // The case-fold comparison IDs have the form fold-XXXX (one Unicode block).
        _ => id.Length == 9 && id.StartsWith("fold-", StringComparison.Ordinal)
    };

    private static string Join(TextVector vector, bool phrase)
    {
        // These short examples have neither saturated nor truncated positions.
        // Reassemble IX-T1's independent vector value in original document order.
        var occurrences = vector.Lexemes.SelectMany(lexeme => lexeme.Positions.Select(position =>
            (position.Position, lexeme.Text))).OrderBy(word => word.Position);
        var result = new StringBuilder();
        int previous = 0;
        foreach (var word in occurrences)
        {
            if (previous != 0)
            {
                int gap = word.Position - previous;
                result.Append(!phrase ? " & " : gap == 1 ? " <-> " : " <" + gap.ToString(CultureInfo.InvariantCulture) + "> ");
            }

            result.Append('\'').Append(word.Text).Append('\'');
            previous = word.Position;
        }

        return result.ToString();
    }
}
