using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;

using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal static class DocumentFieldSamples
{
    internal const int SampleDocumentLimit = 1_000;
    internal const int SampleDepthLimit = 16;
    internal const int SampleRowLimit = 4_096;

    // Also the ordinal output order within a path.
    private static readonly string[] _types = ["array", "boolean", "null", "number", "object", "string"];

    internal static IEnumerable<JsonElement> Enumerate(DocumentDatabase database, DocumentOperation operation,
        SortedSet<string>? filter, DocumentNestedExecutionContext? nested, CancellationToken cancellationToken)
    {
        var snapshot = operation.Context.Snapshot;
        var memory = operation.GetStatementMemory(cancellationToken);
        using var collectionMemory = memory.Reserve();
        IEnumerable<string> names = filter is null ? database.Catalog.GetCollectionNamesForSampling(collectionMemory.Charge) : filter;
        string catalog = database.Name.ToString();
        long work = 0;
        foreach (string name in names)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (database.Catalog.FindCollection(name, snapshot) is not { } collection) { continue; }
            using var pathsMemory = memory.Reserve();
            pathsMemory.Charge(192);
            var paths = new SampledPaths(pathsMemory);
            int sampled;
            bool complete;
            using (var entriesMemory = memory.Reserve())
            {
                var sample = database.Catalog.GetDocumentSample(collection.Id, snapshot, SampleDocumentLimit,
                    entriesMemory.Charge, cancellationToken);
                sampled = sample.Entries.Length;
                complete = sample.Complete;
                entriesMemory.Charge(864);
                var buffer = new PathBuffer(entriesMemory);
                for (int i = 0; i < sampled; i++)
                {
                    if (nested is not null) { nested.ConsumeWork(cancellationToken); }
                    else { DocumentNestedExecutionContext.ConsumeWork(operation, database.Engine.EngineOptions.StatementWorkBudget, ref work, cancellationToken); }

                    var entry = sample.Entries[i];
                    using var inputMemory = memory.Reserve();
                    // Cover the input copy and transient UTF-8 scratch used to decode escaped names.
                    inputMemory.Charge(384L + 3L * entry.Length);
                    operation.Session.LastQueryDocumentsRead++;
                    var content = database.DataStorage.ReadContentForTraversal(DocumentDatabase.Content(entry));
                    try
                    {
                        SampleDocument(content.Span, i + 1, paths, buffer, cancellationToken);
                    }
                    catch (JsonException error)
                    {
                        throw new StorageCorruptionException(string.Format(CultureInfo.CurrentCulture,
                            ErrorMessages.DocumentStorageReadContentFailure2, error.Message));
                    }
                }
            }

            foreach (string path in paths.GetOrderedPaths())
            {
                var field = paths[path];
                for (int kind = 0; kind < _types.Length; kind++)
                {
                    int documents = field.Counts[kind].Documents;
                    if (documents == 0) { continue; }
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return FieldDocument(memory, catalog, collection.Name, path, field.Depth, _types[kind],
                        documents, sampled, complete, paths.Complete);
                }
            }
        }
    }

    private static void SampleDocument(ReadOnlySpan<byte> content, int document, SampledPaths paths, PathBuffer buffer,
        CancellationToken cancellationToken)
    {
        var reader = new Utf8JsonReader(content, new JsonReaderOptions { MaxDepth = 128 });
        reader.Read();
        VisitChildren(ref reader, buffer, 0, 1, document, paths, cancellationToken);
        reader.Read(); // Check for trailing content even when the document root is a scalar.
    }

    private static void VisitChildren(ref Utf8JsonReader reader, PathBuffer buffer, int prefix, int depth, int document,
        SampledPaths paths, CancellationToken cancellationToken)
    {
        if (reader.TokenType == JsonTokenType.StartObject)
        {
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int length = buffer.AppendProperty(prefix, ref reader);
                reader.Read();
                VisitValue(ref reader, buffer, length, depth, document, paths, cancellationToken);
            }
        }
        else if (reader.TokenType == JsonTokenType.StartArray && reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            int length = buffer.AppendElements(prefix);
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                VisitValue(ref reader, buffer, length, depth, document, paths, cancellationToken);
            }
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray);
        }
    }

    private static void VisitValue(ref Utf8JsonReader reader, PathBuffer buffer, int length, int depth, int document,
        SampledPaths paths, CancellationToken cancellationToken)
    {
        int kind = reader.TokenType switch
        {
            JsonTokenType.StartArray => 0,
            JsonTokenType.True or JsonTokenType.False => 1,
            JsonTokenType.Null => 2,
            JsonTokenType.Number => 3,
            JsonTokenType.StartObject => 4,
            _ => 5, // string
        };
        paths.Record(buffer.Path(length), kind, depth, document);
        if (depth < SampleDepthLimit)
        {
            VisitChildren(ref reader, buffer, length, depth + 1, document, paths, cancellationToken);
        }
        else { reader.Skip(); }
    }

    private static JsonElement FieldDocument(DocumentAggregateMemory memory, string catalog, string collection, string path,
        int depth, string type, int documents, int sampled, bool complete, bool pathListComplete)
    {
        // JSON can take six bytes per UTF-16 unit. Charge the encoded row and its
        // parsed/owned representations before creating the writer buffer.
        long capacity = 512L + 6L * (catalog.Length + (long)collection.Length + path.Length);
        using var scratch = memory.Reserve();
        scratch.Charge(1024L + 3L * capacity);
        var buffer = new ArrayBufferWriter<byte>((int)Math.Min(capacity, int.MaxValue));
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("COLLECTION_CATALOG", catalog);
            writer.WriteString("COLLECTION_NAME", collection);
            writer.WriteString("FIELD_PATH", path);
            writer.WriteNumber("FIELD_DEPTH", depth);
            writer.WriteString("DATA_TYPE", type);
            writer.WriteNumber("DOCUMENT_COUNT", documents);
            writer.WriteNumber("SAMPLED_DOCUMENTS", sampled);
            writer.WriteBoolean("IS_SAMPLE_COMPLETE", complete);
            writer.WriteBoolean("IS_PATH_LIST_COMPLETE", pathListComplete);
            writer.WriteEndObject();
        }
        using var parsed = JsonDocument.Parse(buffer.WrittenMemory);
        return parsed.RootElement.Clone();
    }

    private sealed class SampledPaths
    {
        private readonly DocumentAggregateMemory.Reservation _memory;
        private readonly Dictionary<string, FieldPath> _paths = new(StringComparer.Ordinal);
        private int _rows;

        internal SampledPaths(DocumentAggregateMemory.Reservation memory) { _memory = memory; }

        internal bool Complete { get; private set; } = true;
        internal FieldPath this[string path] => _paths[path];

        internal string[] GetOrderedPaths()
        {
            _memory.Charge(24L + 8L * _paths.Count);
            var ordered = new string[_paths.Count];
            _paths.Keys.CopyTo(ordered, 0);
            Array.Sort(ordered, StringComparer.Ordinal);
            return ordered;
        }

        internal void Record(ReadOnlySpan<char> path, int kind, int depth, int document)
        {
            if (!_paths.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(path, out var field))
            {
                if (_rows == SampleRowLimit) { Complete = false; return; }
                // Reserve the key, counters and amortized dictionary growth before allocating any of them.
                _memory.Charge(256L + 2L * path.Length);
                field = new FieldPath(depth);
                _paths.Add(path.ToString(), field);
            }

            ref var count = ref field.Counts[kind];
            if (count.LastDocument == document) { return; }
            if (count.Documents == 0)
            {
                if (_rows == SampleRowLimit) { Complete = false; return; }
                _rows++;
            }
            count.LastDocument = document;
            count.Documents++;
        }
    }

    private sealed class FieldPath
    {
        internal FieldPath(int depth) { Depth = depth; }

        internal int Depth { get; }
        internal FieldCount[] Counts { get; } = new FieldCount[_types.Length];
    }

    private struct FieldCount
    {
        internal int Documents;
        internal int LastDocument;
    }

    private sealed class PathBuffer
    {
        private readonly DocumentAggregateMemory.Reservation _memory;
        private char[] _name = new char[128];
        private char[] _path = new char[256];

        internal PathBuffer(DocumentAggregateMemory.Reservation memory) { _memory = memory; }

        internal ReadOnlySpan<char> Path(int length) => _path.AsSpan(0, length);

        internal int AppendElements(int prefix)
        {
            EnsureCapacity(ref _path, prefix + 3, prefix);
            "[*]".AsSpan().CopyTo(_path.AsSpan(prefix));
            return prefix + 3;
        }

        internal int AppendProperty(int prefix, ref Utf8JsonReader reader)
        {
            int rawLength = reader.ValueSpan.Length;
            EnsureCapacity(ref _name, rawLength, 0);
            var name = _name.AsSpan(0, reader.CopyString(_name));
            if (name.IsEmpty)
            {
                EnsureCapacity(ref _path, prefix + 4, prefix);
                "['']".AsSpan().CopyTo(_path.AsSpan(prefix));
                return prefix + 4;
            }

            // A root keyword needs quoting. After a dot the OQL parser also accepts
            // keyword tokens as property names.
            var lexer = new TokenLexer(name, new TokenLexerOptions
            {
                Keywords = prefix == 0 ? OqlLanguageProfile.Instance.Keywords : [],
            });
            bool plain = lexer.MoveNext() && lexer.Current.Type == TokenType.Identifier && lexer.Current.Value.Length == name.Length;
            int start = prefix + (prefix == 0 ? 0 : 1);
            int length = start + name.Length;
            if (!plain)
            {
                length += 2;
                foreach (char character in name) { if (character == '"') { length++; } }
            }
            EnsureCapacity(ref _path, length, prefix);
            if (prefix != 0) { _path[prefix] = '.'; }
            if (plain) { name.CopyTo(_path.AsSpan(start)); }
            else
            {
                _path[start++] = '"';
                foreach (char character in name)
                {
                    _path[start++] = character;
                    if (character == '"') { _path[start++] = '"'; }
                }
                _path[start] = '"';
            }
            return length;
        }

        private void EnsureCapacity(ref char[] buffer, int required, int copy)
        {
            if (required <= buffer.Length) { return; }
            int capacity = Math.Max(required, buffer.Length * 2);
            // The previous buffer may still be live during growth. Keep its
            // reservation until the end of this collection's scan.
            _memory.Charge(24L + 2L * capacity);
            var grown = new char[capacity];
            buffer.AsSpan(0, copy).CopyTo(grown);
            buffer = grown;
        }
    }
}
