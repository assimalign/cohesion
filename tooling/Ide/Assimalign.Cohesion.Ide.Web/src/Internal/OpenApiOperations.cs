using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

using Assimalign.Cohesion.OpenApi;
using Assimalign.Cohesion.OpenApi.Serialization;

namespace Assimalign.Cohesion.Ide.Web.Internal;

internal static class OpenApiOperations
{
    internal static IEnumerable<ApiOperation> Read(string text, string format, CancellationToken cancellationToken = default)
    {
        var document = format == "yaml" ? OpenApiYaml.Parse(text) : OpenApiJson.Parse(text);
        if (document.Paths is null) { yield break; }
        var components = document.Components;
        foreach (var (path, item) in document.Paths.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var resolved = Resolve(item, "pathItems", components?.PathItems);
            foreach (var (method, operation) in resolved.Operations)
            {
                yield return Describe(path, method.ToString().ToUpperInvariant(), resolved, operation, components);
            }
            foreach (var (method, operation) in resolved.AdditionalOperations)
            {
                yield return Describe(path, method, resolved, operation, components);
            }
        }
    }

    private static ApiOperation Describe(string path, string method, OpenApiPathItem item,
        OpenApiOperation operation, OpenApiComponents? components)
    {
        var properties = new List<ToolProperty>();
        if (operation.OperationId is { } id) { properties.Add(new("Operation ID", id)); }
        if (operation.Summary is { } summary) { properties.Add(new("Summary", summary)); }

        // Operation parameters override path-level declarations by (name, location).
        var parameters = new Dictionary<(string, ParameterLocation), OpenApiParameter>();
        foreach (var entry in item.Parameters.Concat(operation.Parameters))
        {
            var parameter = Resolve(entry, "parameters", components?.Parameters);
            parameters[(parameter.Name, parameter.In)] = parameter;
        }
        var examples = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var parameter in parameters.Values)
        {
            string location = parameter.In.ToString().ToLowerInvariant();
            properties.Add(new("Parameter", $"{parameter.Name} ({location}, {(parameter.Required ? "required" : "optional")})"));
            if (parameter.In != ParameterLocation.Path) { continue; }
            var example = parameter.Example ?? parameter.Examples.Values.FirstOrDefault()?.Value
                ?? SchemaExample(parameter.Schema, components);
            if (example is not null)
            {
                examples[parameter.Name] = example is OpenApiValueNode { Kind: OpenApiValueKind.String } value
                    ? value.GetString().ReplaceLineEndings(" ") : Json(example);
            }
        }
        string? body = null;
        if (operation.RequestBody is { } request)
        {
            var content = Resolve(request, "requestBodies", components?.RequestBodies).Content;
            properties.Add(new("Request body", string.Join(", ", content.Keys)));
            foreach (var (media, description) in content)
            {
                if (!media.Equals("application/json", StringComparison.OrdinalIgnoreCase)
                    && !media.EndsWith("+json", StringComparison.OrdinalIgnoreCase)) { continue; }
                var example = SchemaExample(description.Schema, components);
                body = example is null ? "{}" : Json(example, indented: true);
                if (media.Equals("application/json", StringComparison.OrdinalIgnoreCase)) { break; }
            }
        }
        return new(operation.Tags.FirstOrDefault() is { Length: > 0 } tag ? tag : "default", $"{method} {path}", operation.Summary,
            properties, new(method, path, examples, body));
    }

    private static OpenApiNode? SchemaExample(OpenApiSchema? schema, OpenApiComponents? components)
    {
        if (schema is null) { return null; }
        var resolved = Resolve(schema, "schemas", components?.Schemas);
        return resolved.Example ?? resolved.Examples.FirstOrDefault();
    }

    // Follow only document-local component references. A document never grants
    // permission to fetch other URLs or read files.
    private static T Resolve<T>(T item, string section, IDictionary<string, T>? entries) where T : IOpenApiReferenceable
    {
        if (entries is null || item.Reference is null) { return item; }
        string prefix = $"#/components/{section}/";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (item.Reference?.Ref is { } path && path.StartsWith(prefix, StringComparison.Ordinal) && seen.Add(path))
        {
            string key = path[prefix.Length..].Replace("~1", "/").Replace("~0", "~");
            if (!entries.TryGetValue(key, out var value)) { break; }
            item = value;
        }
        return item;
    }

    private static string Json(OpenApiNode example, bool indented = false)
    {
        var bytes = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(bytes, new JsonWriterOptions { Indented = indented, NewLine = "\n" });
        Write(writer, example);
        writer.Flush();
        return Encoding.UTF8.GetString(bytes.WrittenSpan);
    }

    private static void Write(Utf8JsonWriter writer, OpenApiNode node)
    {
        switch (node)
        {
            case OpenApiObjectNode obj:
                writer.WriteStartObject();
                foreach (var (key, child) in obj)
                {
                    writer.WritePropertyName(key);
                    Write(writer, child);
                }
                writer.WriteEndObject();
                break;
            case OpenApiArrayNode array:
                writer.WriteStartArray();
                foreach (var child in array) { Write(writer, child); }
                writer.WriteEndArray();
                break;
            case OpenApiValueNode value:
                switch (value.Kind)
                {
                    case OpenApiValueKind.String: writer.WriteStringValue(value.GetString()); break;
                    case OpenApiValueKind.Boolean: writer.WriteBooleanValue(value.GetBoolean()); break;
                    case OpenApiValueKind.Integer: writer.WriteNumberValue(value.GetInteger()); break;
                    case OpenApiValueKind.Double: writer.WriteNumberValue(value.GetDouble()); break;
                    default: writer.WriteNullValue(); break;
                }
                break;
        }
    }
}
