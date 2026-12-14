using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Ide.Database.Internal;

internal static class DocumentsCatalogReader
{
    internal const string SystemSchema = "COHESION_SCHEMA";
    internal const string Fields = "FIELDS";

    internal static ImmutableArray<(string Name, string Description)> SystemCollections { get; } =
    [
        ("COLLECTIONS", "Lists visible collections and their owners and index counts."),
        (Fields, "Describes field paths and JSON types sampled from visible documents."),
        ("INDEXES", "Lists index definitions for visible collections."),
        ("OBJECT_OWNERSHIP", "Lists the owner and owning schema of each visible collection."),
    ];

    internal static ImmutableDictionary<string, ImmutableArray<string>> SystemTypes { get; } =
        ImmutableDictionary.Create<string, ImmutableArray<string>>(StringComparer.OrdinalIgnoreCase)
            .Add(SystemSchema, [.. SystemCollections.Select(collection => collection.Name)]);

    internal static bool IsSystemSchema(string? schema) => string.Equals(schema, SystemSchema, StringComparison.OrdinalIgnoreCase);

    internal static async ValueTask<DocumentsCatalog> ReadAsync(DocumentConnection connection,
        CancellationToken cancellationToken = default)
    {
        DocumentResultSet rows;
        try
        {
            rows = await connection.QueryAsync("SELECT * FROM COHESION_SCHEMA.COLLECTIONS", cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (DocumentClientException error) when (error.Code == ProtocolErrorCode.ExecutionFailure
            && error.Diagnostics is [{ Code: "CD01002" }])
        {
            // COLLECTIONS is the statement's only source. CD01002 means the server could not resolve it.
            var names = await connection.GetCollectionsAsync(cancellationToken).ConfigureAwait(false);
            return new([.. names.Select(name => new DocumentCollectionMetadata(name))], HasMetadata: false);
        }

        var indexes = await connection.QueryAsync("SELECT * FROM COHESION_SCHEMA.INDEXES", cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var byCollection = indexes.Documents.ToLookup(row => Text(row, "COLLECTION_NAME"), StringComparer.Ordinal);
        return new([.. rows.Documents.Select(row =>
        {
            string name = Text(row, "COLLECTION_NAME");
            return new DocumentCollectionMetadata(name, Text(row, "COLLECTION_CATALOG"), Text(row, "OWNER"),
                row.GetProperty("OWNING_SCHEMA").GetString(), row.GetProperty("INDEX_COUNT").GetInt32(),
                [.. byCollection[name].Select(index => new DocumentIndexMetadata(Text(index, "INDEX_NAME"),
                    string.Join(", ", index.GetProperty("PATHS").EnumerateArray().Select(path => path.GetString())),
                    index.GetProperty("IS_UNIQUE").GetBoolean(), index.GetProperty("INCLUDE_MISSING").GetBoolean()))]);
        })], HasMetadata: true);
    }

    internal static async ValueTask<DocumentFieldSample> ReadFieldsAsync(DocumentConnection connection, string collection,
        CancellationToken cancellationToken = default)
    {
        var result = await connection.QueryAsync("SELECT * FROM COHESION_SCHEMA.FIELDS WHERE COLLECTION_NAME = @name",
            new Dictionary<string, object?> { ["name"] = collection }, cancellationToken).ConfigureAwait(false);
        if (result.Documents.Count == 0)
        {
            // Empty collections and scalar roots both produce no rows, so no sample statistics are available.
            return new(null, null, null, FrozenDictionary<string, ImmutableArray<DocumentFieldMetadata>>.Empty);
        }

        var first = result.Documents[0];
        int sampled = first.GetProperty("SAMPLED_DOCUMENTS").GetInt32();
        bool pathsComplete = first.GetProperty("IS_PATH_LIST_COMPLETE").GetBoolean();
        var paths = result.Documents.ToLookup(row => Text(row, "FIELD_PATH"), StringComparer.Ordinal);
        var children = new Dictionary<string, List<DocumentFieldMetadata>>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var parts = ReadPath(path.Key, path.First().GetProperty("FIELD_DEPTH").GetInt32());
            string parent = "";
            for (int index = parts.Length - 2; index >= 0; index--)
            {
                string prefix = path.Key[..parts[index].End];
                if (paths.Contains(prefix))
                {
                    parent = prefix;
                    break;
                }
            }

            ImmutableArray<DocumentFieldKind> kinds = [.. path.Select(row =>
                new DocumentFieldKind(Text(row, "DATA_TYPE"), row.GetProperty("DOCUMENT_COUNT").GetInt32()))];
            // Kinds can overlap through an array or be missing when the path list is capped.
            int largest = kinds.Max(kind => kind.Documents);
            int? documents = largest == sampled ? largest : null;
            if (pathsComplete && (kinds.Length == 1 || parts.All(part => part.Name is not null)))
            {
                documents = kinds.Sum(kind => kind.Documents);
            }
            var last = parts[^1];
            if (!children.TryGetValue(parent, out var siblings))
            {
                siblings = [];
                children.Add(parent, siblings);
            }
            siblings.Add(new(path.Key, path.Key[last.Start..last.End], last.Name, kinds, documents));
        }

        return new(sampled, first.GetProperty("IS_SAMPLE_COMPLETE").GetBoolean(), pathsComplete,
            children.ToFrozenDictionary(entry => entry.Key, entry => entry.Value.ToImmutableArray(), StringComparer.Ordinal));
    }

    private static (int Start, int End, string? Name)[] ReadPath(string path, int depth)
    {
        if (depth < 1 || depth > path.Length)
        {
            throw new FormatException(ErrorMessages.DocumentFieldPathInvalid);
        }
        var parts = new (int Start, int End, string? Name)[depth];
        var lexer = new TokenLexer(path, new TokenLexerOptions { Keywords = [] });
        int count = 0;
        int end = 0;
        while (lexer.MoveNext())
        {
            var token = lexer.Current;
            if (token.Position != end || count == parts.Length)
            {
                break;
            }

            bool dotted = count > 0 && token.Type == TokenType.Dot;
            if (dotted)
            {
                if (!lexer.MoveNext() || lexer.Current.Position != end + 1)
                {
                    break;
                }
                token = lexer.Current;
            }

            if (!dotted && token.Type == TokenType.LeftBracket)
            {
                if (!lexer.MoveNext() || lexer.Current.Position != token.Position + 1
                    || !(lexer.Current.Type == TokenType.Asterisk || lexer.Current.Value.SequenceEqual("''")))
                {
                    break;
                }
                string? name = lexer.Current.Type == TokenType.Asterisk ? null : "";
                int bracket = lexer.Current.Position + lexer.Current.Value.Length;
                if (!lexer.MoveNext() || lexer.Current.Type != TokenType.RightBracket || lexer.Current.Position != bracket)
                {
                    break;
                }
                end = bracket + 1;
                parts[count++] = (token.Position, end, name);
            }
            else if ((count == 0 || dotted) && token.Type is TokenType.Identifier or TokenType.QuotedIdentifier)
            {
                var word = new Word(token.Type, token.Value.ToString(), token.Position);
                end = word.End;
                parts[count++] = (word.Start, word.End, word.Name);
            }
            else
            {
                break;
            }
        }
        if (count != depth || end != path.Length)
        {
            throw new FormatException(ErrorMessages.DocumentFieldPathInvalid);
        }
        return parts;
    }

    private static string Text(JsonElement row, string property) => row.GetProperty(property).GetString()!;
}
