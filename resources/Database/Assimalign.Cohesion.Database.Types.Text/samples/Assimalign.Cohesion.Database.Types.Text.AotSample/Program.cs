using System;

namespace Assimalign.Cohesion.Database.Types.Text.AotSample;

internal static class Program
{
    private static int Main()
    {
        int checks = 0;
        TextVector simple = TextAnalyzer.Simple.Analyze("FOX fox 42");
        if (simple.Lexemes.Count == 2 && simple.Lexemes[1].Text == "fox" && simple.Lexemes[1].Positions.Count == 2)
        {
            checks++;
        }

        TextVector english = TextAnalyzer.English.Analyze("the skies running relational");
        if (english.Lexemes.Count == 3 && english.Lexemes[0].Text == "relat" && english.Lexemes[1].Text == "run" && english.Lexemes[2].Text == "sky")
        {
            checks++;
        }

        TextAnalyzer accents = TextAnalyzer.Create(TextAnalyzerDescriptor.Create("simple", 1, true));
        TextVector folded = accents.Analyze("CAFÉ İSTANBUL Σ ς 𐐀");
        if (folded.Lexemes.Count == 4 && folded.Lexemes[0].Text == "cafe" && folded.Lexemes[1].Text == "istanbul"
            && folded.Lexemes[2].Positions.Count == 2 && folded.Lexemes[3].Text == "𐐨")
        {
            checks++;
        }

        try
        {
            TextAnalyzer.Create(TextAnalyzerDescriptor.Create("english", 2));
        }
        catch (TextException error) when (error.Code == TextErrorCode.AnalyzerVersionMismatch)
        {
            checks++;
        }

        TextVector value = TextVector.Create([TextLexeme.Create("fox", [TextPosition.Create(20000, TextWeight.A)])]);
        if (value.Lexemes[0].Positions[0] == TextPosition.Create(16383, TextWeight.A)
            && value.Equals(TextVector.Create(value.Lexemes)))
        {
            checks++;
        }

        TextAnalyzer analyzer = TextAnalyzer.English;
        TextVector document = analyzer.Analyze("Fox is running.");
        TextQuery explicitQuery = TextQuery.Create(TextQueryNode.Create(TextQueryKind.Phrase,
            TextQueryNode.Create("fox"), TextQueryNode.Create("run"), distance: 2));
        TextQuery operators = TextQuery.Parse(analyzer, "FOX <2> running");
        if (operators.Equals(explicitQuery) && TextQuery.ParseLiteral(operators.ToString()).Equals(explicitQuery)
            && TextQuery.ParseCanonical(operators.ToString()).Equals(explicitQuery) && operators.Matches(document))
        {
            checks++;
        }

        TextQuery plain = TextQuery.ParsePlain(analyzer, "fox running");
        if (plain.Matches(document) && !plain.Matches(analyzer.Analyze("fox")))
        {
            checks++;
        }

        if (TextQuery.ParsePhrase(analyzer, "fox is running").Equals(operators))
        {
            checks++;
        }

        TextQuery web = TextQuery.ParseWeb(analyzer, "\"fox is running\" -owl");
        if (web.Matches(document) && !web.Matches(analyzer.Analyze("Fox is running past an owl.")))
        {
            checks++;
        }

        TextQuery optional = TextQuery.ParseLucene(analyzer, "+fox running");
        TextQuery required = TextQuery.ParsePlain(analyzer, "fox");
        TextVector foxOnly = analyzer.Analyze("fox");
        if (optional.Matches(foxOnly) && !optional.Matches(analyzer.Analyze("running"))
            && optional.Equals(TextQuery.ParseCanonical(optional.ToString())))
        {
            checks++;
        }

        float[] weights = [0.15f, 0.25f, 0.5f, 1f];
        if (operators.Rank(document, weights, TextRankNormalization.RankPlusOne) > 0
            && optional.Rank(document) > required.Rank(document) && optional.Rank(foxOnly) == required.Rank(foxOnly))
        {
            checks++;
        }

        if (operators.RankCoverDensity(document, weights, TextRankNormalization.RankPlusOne) > 0
            && optional.RankCoverDensity(document) > required.RankCoverDensity(document)
            && optional.RankCoverDensity(foxOnly) == required.RankCoverDensity(foxOnly))
        {
            checks++;
        }

        const int expectedChecks = 12;
        Console.WriteLine($"Database.Types.Text NativeAOT: {checks}/{expectedChecks} checks passed.");
        return checks == expectedChecks ? 0 : 1;
    }
}
