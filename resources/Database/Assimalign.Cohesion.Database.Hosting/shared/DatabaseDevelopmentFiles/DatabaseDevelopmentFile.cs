using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

using Assimalign.Cohesion.Hosting.Internal;
using static Assimalign.Cohesion.Hosting.Internal.DevelopmentFileFormat;

// Deviates from the repo RootNamespace rule per design decision: linked source keeps the
// Database.Hosting namespace in every consumer (general-rules.md, Shared source).
namespace Assimalign.Cohesion.Database.Hosting.Internal;

/// <summary>
/// One engine as <c>database.json</c> lists it. <see cref="Model"/> is the engine model's name
/// (<c>Sql</c>, <c>Document</c>, <c>Graph</c>, <c>KeyValuePair</c>, <c>Blob</c>).
/// </summary>
internal sealed record DatabaseEngineEntry(string Name, string Model, string[] Endpoints, string[] Databases);

/// <summary>
/// The <c>database.json</c> a Database application publishes: its engines, where each listens and
/// which databases are open. Database.Hosting writes it, the IDE's Database tool reads it; both
/// compile this file.
/// </summary>
/// <remarks>
/// Example:
/// <code>
/// {
///   "schema": 1,
///   "engines": [
///     { "name": "catalog", "model": "Sql", "endpoints": [ "cohesion-db://127.0.0.1:7000" ], "databases": [ "books" ] },
///     { "name": "cache", "model": "KeyValuePair", "endpoints": [ "cohesion-db://127.0.0.1:7001" ], "databases": [ "sessions" ] }
///   ]
/// }
/// </code>
/// </remarks>
internal sealed record DatabaseDevelopmentFile(DatabaseEngineEntry[] Engines)
{
    internal const string FileName = "database.json";
    internal const int MaxEngines = 64;

    internal byte[] Serialize()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteNumber("schema", 1);
        writer.WriteStartArray("engines");
        foreach (DatabaseEngineEntry engine in Engines)
        {
            writer.WriteStartObject();
            writer.WriteString("name", engine.Name);
            writer.WriteString("model", engine.Model);
            WriteStrings(writer, "endpoints", engine.Endpoints);
            WriteStrings(writer, "databases", engine.Databases);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    internal static bool TryParse(ReadOnlyMemory<byte> utf8, [NotNullWhen(true)] out DatabaseDevelopmentFile? file)
    {
        file = null;
        if (!TryOpen(utf8, DevelopmentFile.MaxContentBytes, schema: 1, out var document)) { return false; }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (!TryArray(root, "engines", MaxEngines, out JsonElement items)) { return false; }

            var engines = new DatabaseEngineEntry[items.GetArrayLength()];
            int index = 0;
            foreach (JsonElement item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !TryString(item, "name", out string? name) || string.IsNullOrWhiteSpace(name)
                    || !TryString(item, "model", out string? model) || string.IsNullOrWhiteSpace(model)
                    || !TryStrings(item, "endpoints", 16, out string[] endpoints)
                    || !TryStrings(item, "databases", 256, out string[] databases)
                    || Array.Exists(databases, string.IsNullOrWhiteSpace))
                {
                    return false;
                }
                engines[index++] = new DatabaseEngineEntry(name, model, endpoints, databases);
            }

            file = new DatabaseDevelopmentFile(engines);
            return true;
        }
    }

    internal bool HasSameContent(DatabaseDevelopmentFile other)
    {
        if (Engines.Length != other.Engines.Length) { return false; }
        for (int i = 0; i < Engines.Length; i++)
        {
            DatabaseEngineEntry first = Engines[i];
            DatabaseEngineEntry second = other.Engines[i];
            if (first.Name != second.Name || first.Model != second.Model
                || !first.Endpoints.AsSpan().SequenceEqual(second.Endpoints)
                || !first.Databases.AsSpan().SequenceEqual(second.Databases))
            {
                return false;
            }
        }
        return true;
    }
}
