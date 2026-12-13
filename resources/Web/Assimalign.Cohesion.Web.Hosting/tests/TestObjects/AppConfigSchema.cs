using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

using Assimalign.Cohesion.JsonSchema;

namespace Assimalign.Cohesion.Web.Hosting.Tests.TestObjects;

/// <summary>
/// The Web appconfig schema, <c>assets/schemas/appconfig.web.schema.json</c>, read from the repository
/// the tests were built from, with a walk from a configuration path to the property schemas that
/// describe it.
/// </summary>
/// <remarks>
/// The walk follows <c>properties</c>, then <c>additionalProperties</c> where no property matches, and
/// looks through local <c>$ref</c>, <c>allOf</c>, <c>anyOf</c> and <c>oneOf</c>. Property names compare
/// ordinally, so the schema's spelling must match the binder's. <c>if</c>/<c>then</c>/<c>else</c> only
/// constrain properties already declared, so the walk leaves them out.
/// </remarks>
internal sealed class AppConfigSchema
{
    /// <summary>
    /// The schema's file name under <c>assets/schemas</c>.
    /// </summary>
    public const string FileName = "appconfig.web.schema.json";

    private static readonly string[] _inPlaceApplicators = ["allOf", "anyOf", "oneOf"];

    private readonly JsonElement _root;

    private AppConfigSchema(string text, JsonSchemaDocument document)
    {
        using JsonDocument parsed = JsonDocument.Parse(text);
        _root = parsed.RootElement.Clone();
        Document = document;
    }

    /// <summary>
    /// Gets the schema, loaded and checked against its meta-schema.
    /// </summary>
    public JsonSchemaDocument Document { get; }

    /// <summary>
    /// Loads the schema from the repository.
    /// </summary>
    /// <returns>The schema.</returns>
    public static AppConfigSchema Load()
    {
        string text = File.ReadAllText(System.IO.Path.Combine(RepositoryDirectory.Find(), "assets", "schemas", FileName));
        JsonSchemaDocument document = JsonSchemaDocument.Parse(text, new JsonSchemaDocumentOptions { ValidateSchema = true });
        return new AppConfigSchema(text, document);
    }

    /// <summary>
    /// Walks <paramref name="path"/> through the schema.
    /// </summary>
    /// <param name="path">A colon-delimited configuration path.</param>
    /// <param name="visited">Receives the JSON Pointer of each property schema the walk passed through.</param>
    /// <returns><see langword="true"/> when every segment is described.</returns>
    public bool TryResolve(string path, ISet<string> visited)
    {
        List<string> current = [string.Empty];
        foreach (string segment in path.Split(':'))
        {
            List<string> properties = [];
            List<string> additional = [];
            foreach (string pointer in current)
            {
                foreach (string container in Containers(pointer))
                {
                    JsonElement schema = Resolve(container);
                    if (schema.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    if (schema.TryGetProperty("properties", out JsonElement declared)
                        && declared.TryGetProperty(segment, out _))
                    {
                        properties.Add($"{container}/properties/{Escape(segment)}");
                    }
                    else if (schema.TryGetProperty("additionalProperties", out JsonElement open)
                        && open.ValueKind == JsonValueKind.Object)
                    {
                        additional.Add($"{container}/additionalProperties");
                    }
                }
            }

            current = properties.Count > 0 ? properties : additional;
            if (current.Count == 0)
            {
                return false;
            }

            foreach (string pointer in properties)
            {
                visited.Add(pointer);
            }
        }

        return true;
    }

    /// <summary>
    /// Lists the JSON Pointer of every property schema under the root property <paramref name="name"/>,
    /// that property included.
    /// </summary>
    /// <param name="name">The root property.</param>
    /// <returns>The pointers.</returns>
    public IReadOnlySet<string> PropertiesUnder(string name)
    {
        HashSet<string> result = new(StringComparer.Ordinal);
        HashSet<string> walked = new(StringComparer.Ordinal);
        string start = $"/properties/{Escape(name)}";
        result.Add(start);
        Collect(start, result, walked);
        return result;
    }

    private void Collect(string pointer, HashSet<string> result, HashSet<string> walked)
    {
        foreach (string container in Containers(pointer))
        {
            if (!walked.Add(container))
            {
                continue;
            }

            JsonElement schema = Resolve(container);
            if (schema.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (schema.TryGetProperty("properties", out JsonElement declared))
            {
                foreach (JsonProperty property in declared.EnumerateObject())
                {
                    string child = $"{container}/properties/{Escape(property.Name)}";
                    result.Add(child);
                    Collect(child, result, walked);
                }
            }

            if (schema.TryGetProperty("additionalProperties", out JsonElement open) && open.ValueKind == JsonValueKind.Object)
            {
                Collect($"{container}/additionalProperties", result, walked);
            }
        }
    }

    // The schema at pointer and every schema it applies in place: its local $ref targets and the
    // branches of allOf, anyOf and oneOf, transitively.
    private IEnumerable<string> Containers(string pointer)
    {
        HashSet<string> seen = new(StringComparer.Ordinal);
        Stack<string> pending = new();
        pending.Push(pointer);
        while (pending.Count > 0)
        {
            string next = pending.Pop();
            if (!seen.Add(next))
            {
                continue;
            }

            yield return next;
            JsonElement schema = Resolve(next);
            if (schema.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (schema.TryGetProperty("$ref", out JsonElement reference))
            {
                string target = reference.GetString()!;
                if (!target.StartsWith('#'))
                {
                    throw new InvalidOperationException($"The walk follows local references only: {target}.");
                }

                pending.Push(target[1..]);
            }

            foreach (string keyword in _inPlaceApplicators)
            {
                if (schema.TryGetProperty(keyword, out JsonElement branches))
                {
                    for (int i = 0; i < branches.GetArrayLength(); i++)
                    {
                        pending.Push($"{next}/{keyword}/{i}");
                    }
                }
            }
        }
    }

    private JsonElement Resolve(string pointer)
    {
        JsonElement current = _root;
        if (pointer.Length == 0)
        {
            return current;
        }

        foreach (string token in pointer[1..].Split('/'))
        {
            string name = token.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            current = current.ValueKind == JsonValueKind.Array
                ? current[int.Parse(name, System.Globalization.CultureInfo.InvariantCulture)]
                : current.GetProperty(name);
        }

        return current;
    }

    private static string Escape(string name)
    {
        return name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
    }
}
