using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;

using Assimalign.Cohesion.Database.Documents.Catalog;
using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Transactions;

using Assimalign.Cohesion.Database.Documents.Protocol;

namespace Assimalign.Cohesion.Database.Documents.Internal;

// These names describe document-shaped catalog projections, never stored collections.
internal static class DocumentSystemCollections
{
    internal const string Indexes = "COHESION_SCHEMA.INDEXES";
    internal const string Ownership = "COHESION_SCHEMA.OBJECT_OWNERSHIP";
    internal const string Collections = "COHESION_SCHEMA.COLLECTIONS";
    internal const string Fields = "COHESION_SCHEMA.FIELDS";

    internal static string? Find(string name)
        => string.Equals(name, Indexes, StringComparison.OrdinalIgnoreCase) ? Indexes :
            string.Equals(name, Ownership, StringComparison.OrdinalIgnoreCase) ? Ownership :
            string.Equals(name, Collections, StringComparison.OrdinalIgnoreCase) ? Collections :
            string.Equals(name, Fields, StringComparison.OrdinalIgnoreCase) ? Fields : null;

    internal static void EnsureReadOnly(string name, Location? location = null)
    {
        if (Find(name) is string systemName)
        {
            throw new DocumentPlanningException("CD04004", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.CollectionsEnsureReadOnlyFailure, systemName), location);
        }
    }

    internal static IEnumerable<JsonElement> Enumerate(DocumentDatabase database, DocumentOperation operation,
        DocumentSystemCollectionPlan plan, CancellationToken cancellationToken, DocumentNestedExecutionContext? nested = null)
        => plan is DocumentFieldSamplePlan fields
            ? DocumentFieldSamples.Enumerate(database, operation, fields.CollectionFilter, nested, cancellationToken)
            : Enumerate(database, operation.Context.Snapshot, plan.Name, cancellationToken);

    private static IEnumerable<JsonElement> Enumerate(DocumentDatabase database, TransactionSnapshot snapshot,
        string name, CancellationToken cancellationToken)
    {
        // Every lookup uses the same statement snapshot, including a transaction's
        // own writes. No content records or synthetic catalog entries are created.
        foreach (var collection in database.Catalog.GetCollections(snapshot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (name == Ownership)
            {
                yield return OwnershipDocument(database.Name.ToString(), collection);
            }
            else if (name == Collections)
            {
                yield return CollectionDocument(database.Name.ToString(), collection, database.Catalog.GetIndexes(collection.Id, snapshot).Count);
            }
            else
            {
                foreach (var index in database.Catalog.GetIndexes(collection.Id, snapshot))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return IndexDocument(database.Name.ToString(), collection.Name, index);
                }
            }
        }
    }

    private static JsonElement IndexDocument(string database, string collection, DocumentIndexMetadata index)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("COLLECTION_CATALOG", database);
            writer.WriteString("COLLECTION_NAME", collection);
            writer.WriteString("INDEX_NAME", index.Name);
            writer.WriteString("PATH", DocumentIndexRendering.Key(index, 0));
            writer.WriteStartArray("PATHS");
            for (int ordinal = 0; ordinal < index.Keys.Count; ordinal++) { writer.WriteStringValue(DocumentIndexRendering.Key(index, ordinal)); }
            writer.WriteEndArray();
            writer.WriteBoolean("IS_UNIQUE", index.IsUnique);
            writer.WriteBoolean("INCLUDE_MISSING", index.IncludeMissing);
            writer.WriteString("INDEX_KIND", index.IsGeo ? "GEO" : index.Planar.HasValue ? "PLANAR" : index.Dimension != 0 ? "VECTOR" : index.AnalyzerId == 0 ? "BTREE" : "FTS");
            writer.WriteString("ANALYZER", index.AnalyzerId == 0 ? null : DocumentTextAnalysis.Analyzer(index.AnalyzerId).Descriptor.Name);
            if (index.Dimension == 0) { writer.WriteNull("DIMENSION"); }
            else { writer.WriteNumber("DIMENSION", index.Dimension); }
            writer.WriteString("SIMILARITY", DocumentVectorValue.Name(index.Similarity));
            if (index.Planar is { } planar)
            {
                writer.WriteNumber("MIN", planar.Min);
                writer.WriteNumber("MAX", planar.Max);
                writer.WriteNumber("BITS", planar.Bits);
            }
            else
            {
                writer.WriteNull("MIN");
                writer.WriteNull("MAX");
                writer.WriteNull("BITS");
            }
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private static JsonElement OwnershipDocument(string database, DocumentCollectionMetadata collection)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("COLLECTION_CATALOG", database);
            writer.WriteString("COLLECTION_NAME", collection.Name);
            writer.WriteString("OBJECT_TYPE", "COLLECTION");
            writer.WriteString("OBJECT_NAME", collection.Name);
            WriteOwner(writer, collection);
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private static JsonElement CollectionDocument(string database, DocumentCollectionMetadata collection, int indexCount)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("COLLECTION_CATALOG", database);
            writer.WriteString("COLLECTION_NAME", collection.Name);
            WriteOwner(writer, collection);
            writer.WriteNumber("INDEX_COUNT", indexCount);
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private static void WriteOwner(Utf8JsonWriter writer, DocumentCollectionMetadata collection)
    {
        writer.WriteString("OWNER", collection.Owner == DatabaseObjectOwner.Schema ? "Schema" : "Adhoc");
        writer.WriteString("OWNING_SCHEMA", collection.OwningSchema);
    }
}
