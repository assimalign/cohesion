using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;

using Assimalign.Cohesion.Database.Documents.Catalog;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal static class DocumentTextAnalysis
{
    internal static byte AnalyzerId(string? name) => name switch
    {
        null => 0,
        "simple" => 1,
        "english" => 2,
        _ => throw new DocumentCatalogException("CD06105", ErrorMessages.IndexDescriptorInvalid),
    };

    internal static TextAnalyzer Analyzer(byte id) => id switch
    {
        1 when TextAnalyzer.Simple.Descriptor is { Version: 1, FoldAccents: false } => TextAnalyzer.Simple,
        2 when TextAnalyzer.English.Descriptor is { Version: 1, FoldAccents: false } => TextAnalyzer.English,
        _ => throw new DocumentCatalogException("CD06105", ErrorMessages.IndexDescriptorInvalid),
    };

    // A single-byte namespace makes exact and prefix seeks path-local. The
    // single-path case needs no tag and can use the complete dictionary key.
    internal static string Term(int paths, int ordinal, string text)
        => paths == 1 ? text : (char)(ordinal + 1) + text;

    internal static DocumentText Read(ReadOnlyMemory<byte> content, DocumentIndexMetadata index,
        CancellationToken token, Action<long>? reserve)
    {
        if (reserve is not null)
        { DocumentIndexKeys.ReserveDom(content, index.Paths.Sum(path => (long)path.Length), token, reserve); }
        using var document = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 128 });
        var analyzer = Analyzer(index.AnalyzerId);
        try
        {
            var vector = TextVector.Create(Extract());
            return new DocumentText(vector.Lexemes.Select(PostingTerm.Encode).ToArray(), PostingTerm.GetDocumentLength(vector));
        }
        catch (TextException error)
        { throw new DocumentCatalogException("CD02031", ErrorMessages.FullTextVectorLimit, error); }

        IEnumerable<TextLexeme> Extract()
        {
            int offset = 0;
            for (int i = 0; i < index.Paths.Count; i++)
            {
                var value = DocumentIndexKeys.NavigateStored(document.RootElement, DocumentIndexKeys.ParsePath(index.Paths[i]));
                foreach (var item in Strings(value))
                {
                    token.ThrowIfCancellationRequested();
                    reserve?.Invoke(128L + 8L * JsonMarshal.GetRawUtf8Value(item).Length);
                    int end = offset;
                    foreach (var lexeme in analyzer.Analyze(item.GetString()!).Lexemes)
                    {
                        token.ThrowIfCancellationRequested();
                        string term = Term(index.Paths.Count, i, lexeme.Text);
                        if (Encoding.UTF8.GetByteCount(term) > PostingIndex.MaxTermLength)
                        { throw new DocumentCatalogException("CD02026", ErrorMessages.FullTextTermLimit); }
                        reserve?.Invoke(672L + 8L * term.Length + 40L * lexeme.Positions.Count);
                        end = Math.Max(end, offset + lexeme.Positions[^1].Position);
                        yield return TextLexeme.Create(term, lexeme.Positions.Select(p => TextPosition.Create(offset + p.Position)));
                    }
                    // One unused position separates independently analyzed strings.
                    offset = Math.Min(TextVector.MaxPosition, end + 1);
                }
            }
        }

        IEnumerable<JsonElement> Strings(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.String) { yield return value; }
            if (value.ValueKind != JsonValueKind.Array) { yield break; }
            foreach (var element in value.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (element.ValueKind == JsonValueKind.String) { yield return element; }
            }
        }
    }
}
