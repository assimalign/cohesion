using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;

using Assimalign.Cohesion.Database.Graph.Catalog;
using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Graph;

public sealed partial class GraphDatabase
{
    internal static TextAnalyzer Analyzer(string? name) => name switch
    {
        null or "simple" when TextAnalyzer.Simple.Descriptor is { Version: 1, FoldAccents: false } => TextAnalyzer.Simple,
        "english" when TextAnalyzer.English.Descriptor is { Version: 1, FoldAccents: false } => TextAnalyzer.English,
        _ => throw DatabaseException.CreateGraphFailure("CG03015", string.Format(System.Globalization.CultureInfo.CurrentCulture,
            ErrorMessages.FullTextAnalyzer, name)),
    };

    internal static string FieldTerm(int count, int field, string term) => count == 1 ? term : (char)(field + 1) + term;

    private (PostingTerm[] Terms, int Length)? AnalyzeText(string name, TransactionSnapshot snapshot, GraphRecord record,
        Action<int>? visit, Action<long>? reserve, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        visit?.Invoke(1);
        var index = Catalog.FindIndex(name, snapshot);
        if (index is not { Kind: GraphIndexKind.FullText } metadata)
        { throw DatabaseException.CreateGraphFailure("CG06006", ErrorMessages.FullTextUnavailable); }
        if (metadata.ElementKind == GraphIndexElementKind.Node
            ? record.LabelIds is null || !record.LabelIds.Any(metadata.DefinitionIds.Contains)
            : record.Relationship is null || !metadata.DefinitionIds.Contains(record.TypeId)) { return null; }
        var properties = record.Node?.Properties ?? record.Relationship!.Value.Properties;
        var analyzer = Analyzer(metadata.Analyzer);
        bool member = false;
        try
        {
            var vector = TextVector.Create(Extract());
            if (!member) { return null; }
            reserve?.Invoke(256L + vector.Lexemes.Count * 256L);
            visit?.Invoke(1);
            foreach (var term in vector.Lexemes) { visit?.Invoke(1); }
            return (vector.Lexemes.Select(PostingTerm.Encode).ToArray(), PostingTerm.GetDocumentLength(vector));
        }
        catch (TextException error)
        { throw DatabaseException.CreateGraphFailure("CG02009", error.Message); }

        IEnumerable<TextLexeme> Extract()
        {
            int offset = 0;
            for (int field = 0; field < metadata.Properties.Count; field++)
            {
                if (!properties.TryGetValue(metadata.Properties[field], out var value) || value is not string item) { continue; }
                member = true;
                token.ThrowIfCancellationRequested();
                reserve?.Invoke(128L + item.Length * 8L);
                if (visit is not null) { foreach (var rune in item.EnumerateRunes()) { visit(1); } }
                int end = offset;
                foreach (var lexeme in analyzer.Analyze(item).Lexemes)
                {
                    string term = FieldTerm(metadata.Properties.Count, field, lexeme.Text);
                    if (Encoding.UTF8.GetByteCount(term) > PostingIndex.MaxTermLength)
                    { throw DatabaseException.CreateGraphFailure("CG02009", ErrorMessages.FullTextTermLimit); }
                    reserve?.Invoke(672L + 8L * term.Length + 40L * lexeme.Positions.Count);
                    end = Math.Max(end, offset + lexeme.Positions[^1].Position);
                    yield return TextLexeme.Create(term, lexeme.Positions.Select(p => TextPosition.Create(offset + p.Position)));
                }
                offset = Math.Min(TextVector.MaxPosition, end + 1);
            }
        }
    }
}
