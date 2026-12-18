using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text.Json;

using Assimalign.Cohesion.Hosting.Internal;
using static Assimalign.Cohesion.Hosting.Internal.DevelopmentFileFormat;

// Deviates from the repo RootNamespace rule per design decision: linked source keeps the
// Web.Hosting namespace in every consumer (general-rules.md, Shared source).
namespace Assimalign.Cohesion.Web.Hosting.Internal;

/// <summary>
/// One route of a Web application as <c>web.json</c> lists it.
/// </summary>
internal sealed record WebRoute(string[] Methods, string Pattern, string? Name = null);

/// <summary>
/// One OpenAPI document route (<c>json</c> or <c>yaml</c>).
/// </summary>
internal sealed record OpenApiRoute(string Document, string Format);

/// <summary>
/// The <c>web.json</c> a Web application publishes: where it listens, its routes and its OpenAPI
/// documents. Web.Hosting writes it, the IDE's Web tool reads it; both compile this file.
/// </summary>
/// <remarks>
/// Example:
/// <code>
/// {
///   "schema": 1,
///   "endpoints": [ "https://127.0.0.1:5001", "http://127.0.0.1:5000" ],
///   "routes": [ { "methods": [ "GET" ], "pattern": "/books/{id}", "name": "GetBook" } ],
///   "openApi": [ { "document": "/openapi/v1.json", "format": "json" } ]
/// }
/// </code>
/// </remarks>
internal sealed record WebDevelopmentFile(string[] Endpoints, WebRoute[] Routes, OpenApiRoute[] OpenApi, bool RoutesTruncated = false)
{
    internal const string FileName = "web.json";
    internal const int MaxRoutes = 4096;

    internal byte[] Serialize()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteNumber("schema", 1);
        WriteStrings(writer, "endpoints", Endpoints);
        writer.WriteStartArray("routes");
        foreach (WebRoute route in Routes)
        {
            writer.WriteStartObject();
            WriteStrings(writer, "methods", route.Methods);
            writer.WriteString("pattern", route.Pattern);
            if (route.Name is not null) { writer.WriteString("name", route.Name); }
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        if (RoutesTruncated) { writer.WriteBoolean("routesTruncated", true); }
        if (OpenApi.Length > 0)
        {
            writer.WriteStartArray("openApi");
            foreach (OpenApiRoute route in OpenApi)
            {
                writer.WriteStartObject();
                writer.WriteString("document", route.Document);
                writer.WriteString("format", route.Format);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        writer.WriteEndObject();
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    internal static bool TryParse(ReadOnlyMemory<byte> utf8, [NotNullWhen(true)] out WebDevelopmentFile? file)
    {
        file = null;
        if (!TryOpen(utf8, DevelopmentFile.MaxContentBytes, schema: 1, out var document)) { return false; }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (!TryStrings(root, "endpoints", int.MaxValue, out string[] endpoints)
                || Array.Exists(endpoints, static endpoint => !IsWebEndpoint(endpoint))
                || !TryArray(root, "routes", MaxRoutes, out JsonElement entries))
            {
                return false;
            }

            bool truncated = false;
            if (root.TryGetProperty("routesTruncated", out var flag))
            {
                if (flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) { return false; }
                truncated = flag.GetBoolean();
            }

            var routes = new WebRoute[entries.GetArrayLength()];
            int index = 0;
            foreach (JsonElement route in entries.EnumerateArray())
            {
                if (route.ValueKind != JsonValueKind.Object
                    || !TryStrings(route, "methods", int.MaxValue, out string[] methods)
                    || Array.Exists(methods, static method => method.Length is 0 or > 32
                        || method.AsSpan().ContainsAnyExcept("!#$%&'*+-.^_`|~0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ"))
                    || !TryString(route, "pattern", out string? pattern)
                    || !TryString(route, "name", out string? name, optional: true) || name is "")
                {
                    return false;
                }
                routes[index++] = new WebRoute(methods, pattern!, name);
            }

            OpenApiRoute[] documents = [];
            if (root.TryGetProperty("openApi", out var openApi))
            {
                if (openApi.ValueKind != JsonValueKind.Array) { return false; }
                documents = new OpenApiRoute[openApi.GetArrayLength()];
                index = 0;
                foreach (JsonElement entry in openApi.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object
                        || !TryString(entry, "document", out string? pattern)
                        || !TryString(entry, "format", out string? format) || format is not ("json" or "yaml"))
                    {
                        return false;
                    }
                    documents[index++] = new OpenApiRoute(pattern!, format);
                }
            }

            file = new WebDevelopmentFile(endpoints, routes, documents, truncated);
            return true;
        }
    }

    private static bool IsWebEndpoint(string value)
    {
        int prefix = value.StartsWith("https://", StringComparison.Ordinal) ? 8
            : value.StartsWith("http://", StringComparison.Ordinal) ? 7 : 0;
        return prefix != 0 && IPEndPoint.TryParse(value.AsSpan(prefix), out var endpoint) && endpoint.Port > 0;
    }

    /// <summary>
    /// Compares decoded fields, so formatting and unknown properties do not make the IDE redraw.
    /// </summary>
    internal bool HasSameContent(WebDevelopmentFile other)
    {
        if (RoutesTruncated != other.RoutesTruncated || Routes.Length != other.Routes.Length
            || !Endpoints.AsSpan().SequenceEqual(other.Endpoints) || !OpenApi.AsSpan().SequenceEqual(other.OpenApi))
        {
            return false;
        }
        for (int i = 0; i < Routes.Length; i++)
        {
            WebRoute first = Routes[i];
            WebRoute second = other.Routes[i];
            if (first.Pattern != second.Pattern || first.Name != second.Name
                || !first.Methods.AsSpan().SequenceEqual(second.Methods))
            {
                return false;
            }
        }
        return true;
    }
}
