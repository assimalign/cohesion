using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

using Assimalign.Cohesion.JsonSchema;

namespace Assimalign.Cohesion.SchemaCheck;

/// <summary>
/// Checks every schema in a folder that the schema workflow publishes, before it is published.
/// </summary>
/// <remarks>
/// The workflow copies each top-level <c>*.json</c> file of the folder, flat, to the published
/// location, so a schema's URL is the base URI followed by its file name. The check holds each file
/// to that: it is JSON, its <c>$schema</c> names a dialect, its <c>$id</c> is its published URL, it
/// conforms to its meta-schema, every <c>$ref</c> resolves among the folder's schemas, and every
/// entry of its root <c>examples</c> is valid against it.
/// </remarks>
internal sealed partial class SchemaFolderCheck
{
    // Keywords whose value is a schema, an array of schemas, or an object of schemas, across draft-04
    // to 2020-12. Data keywords (examples, default, const, enum) are not walked: a "$ref" in data is
    // not a reference.
    private static readonly string[] _schemaKeywords =
    [
        "additionalItems", "additionalProperties", "contains", "contentSchema", "else", "if", "items",
        "not", "propertyNames", "then", "unevaluatedItems", "unevaluatedProperties",
    ];
    private static readonly string[] _schemaArrayKeywords = ["allOf", "anyOf", "items", "oneOf", "prefixItems"];
    private static readonly string[] _schemaMapKeywords = ["$defs", "definitions", "dependentSchemas", "patternProperties", "properties"];

    private static readonly JsonSchemaEvaluationOptions _evaluationOptions = new()
    {
        FormatAssertion = true,
        OutputFormat = JsonSchemaOutputFormat.Basic,
    };

    private readonly string _directory;
    private readonly Uri _baseUri;
    private readonly List<SchemaDiagnostic> _diagnostics = [];

    /// <summary>
    /// Creates a check of one folder.
    /// </summary>
    /// <param name="directory">The folder that holds the schemas.</param>
    /// <param name="baseUri">The URI the folder is published under. It ends with a slash.</param>
    public SchemaFolderCheck(string directory, Uri baseUri)
    {
        _directory = directory;
        _baseUri = baseUri;
    }

    /// <summary>
    /// Gets the schemas the check loaded, by file name.
    /// </summary>
    public SortedDictionary<string, JsonSchemaDocument> Schemas { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Runs the check.
    /// </summary>
    /// <returns>The problems found, in file order. Empty when every schema passes.</returns>
    public IReadOnlyList<SchemaDiagnostic> Run()
    {
        if (!Directory.Exists(_directory))
        {
            Report(_directory, "The schema folder does not exist.");
            return _diagnostics;
        }

        RejectNestedSchemas();

        string[] files = Directory.GetFiles(_directory, "*.json", SearchOption.TopDirectoryOnly);
        Array.Sort(files, StringComparer.Ordinal);

        // One registry holds every schema, so a reference from one file to another resolves the way an
        // editor resolves it: by the target's published URL.
        JsonSchemaRegistry registry = new();
        Dictionary<string, JsonElement> roots = new(StringComparer.Ordinal);
        foreach (string file in files)
        {
            if (TryLoad(file, registry, out JsonSchemaDocument? document, out JsonElement root))
            {
                Schemas.Add(Path.GetFileName(file), document);
                roots.Add(file, root);
            }
        }

        foreach ((string file, JsonElement root) in roots)
        {
            JsonSchemaDocument document = Schemas[Path.GetFileName(file)];
            CheckReferences(file, root, document.BaseUri!, "", registry);
            CheckExamples(file, root, document);
        }

        return _diagnostics;
    }

    private void RejectNestedSchemas()
    {
        foreach (string directory in Directory.GetDirectories(_directory))
        {
            foreach (string nested in Directory.GetFiles(directory, "*.json", SearchOption.AllDirectories))
            {
                Report(nested, "Only files directly in the schema folder are published. Move the file up, or out of the folder.");
            }
        }
    }

    private bool TryLoad(string file, JsonSchemaRegistry registry, out JsonSchemaDocument document, out JsonElement root)
    {
        document = null!;
        root = default;
        string name = Path.GetFileName(file);
        if (!FileNamePattern().IsMatch(name))
        {
            Report(file, "The file name becomes part of a URL: use lowercase letters, digits, '.' and '-' only.");
            return false;
        }

        try
        {
            using JsonDocument json = JsonDocument.Parse(File.ReadAllBytes(file));
            root = json.RootElement.Clone();
        }
        catch (JsonException exception)
        {
            Report(file, $"The file is not valid JSON: {exception.Message}");
            return false;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            Report(file, "The root of a schema file must be an object.");
            return false;
        }

        if (!root.TryGetProperty("$schema", out JsonElement dialect) || dialect.ValueKind != JsonValueKind.String)
        {
            Report(file, "The root has no \"$schema\". Name the dialect so every editor reads the file the same way (draft-07: \"http://json-schema.org/draft-07/schema#\").");
            return false;
        }

        Uri expected = new(_baseUri, name);
        if (!root.TryGetProperty("$id", out JsonElement id) || id.ValueKind != JsonValueKind.String)
        {
            Report(file, $"The root has no \"$id\". Set it to the URL the schema is published at: \"{expected}\".");
            return false;
        }

        if (!string.Equals(id.GetString(), expected.AbsoluteUri, StringComparison.Ordinal))
        {
            Report(file, $"\"$id\" is \"{id.GetString()}\", but the schema is published at \"{expected}\".");
            return false;
        }

        try
        {
            document = JsonSchemaDocument.Create(root, new JsonSchemaDocumentOptions
            {
                BaseUri = expected,
                Registry = registry,
                ValidateSchema = true,
            });
            return true;
        }
        catch (JsonSchemaException exception)
        {
            string location = string.IsNullOrEmpty(exception.Location) ? "" : $" at {exception.Location}";
            Report(file, $"The schema does not load ({exception.Code}{location}): {exception.Message}");
            return false;
        }
    }

    private void CheckReferences(string file, JsonElement schema, Uri baseUri, string pointer, JsonSchemaRegistry registry)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        // A "$id" that is not a plain-name fragment starts a new base URI for everything below it.
        if (pointer.Length > 0
            && schema.TryGetProperty("$id", out JsonElement id)
            && id.ValueKind == JsonValueKind.String
            && id.GetString() is string idText
            && !idText.StartsWith('#'))
        {
            baseUri = new Uri(baseUri, idText);
        }

        if (schema.TryGetProperty("$ref", out JsonElement reference) && reference.ValueKind == JsonValueKind.String)
        {
            string text = reference.GetString()!;
            if (!Uri.TryCreate(baseUri, text, out Uri? target) || !registry.TryGetSchema(target, out _))
            {
                Report(file, $"{Display(pointer)}/$ref: \"{text}\" does not resolve to a schema in this folder.");
            }
        }

        foreach (JsonProperty property in schema.EnumerateObject())
        {
            string at = $"{pointer}/{Escape(property.Name)}";
            if (Array.IndexOf(_schemaKeywords, property.Name) >= 0 && property.Value.ValueKind == JsonValueKind.Object)
            {
                CheckReferences(file, property.Value, baseUri, at, registry);
            }

            if (Array.IndexOf(_schemaArrayKeywords, property.Name) >= 0 && property.Value.ValueKind == JsonValueKind.Array)
            {
                int index = 0;
                foreach (JsonElement item in property.Value.EnumerateArray())
                {
                    CheckReferences(file, item, baseUri, $"{at}/{index++}", registry);
                }
            }

            if (Array.IndexOf(_schemaMapKeywords, property.Name) >= 0 && property.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty entry in property.Value.EnumerateObject())
                {
                    CheckReferences(file, entry.Value, baseUri, $"{at}/{Escape(entry.Name)}", registry);
                }
            }

            // Before 2019-09, "dependencies" holds a schema or a list of property names per property.
            if (property.Name == "dependencies" && property.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty entry in property.Value.EnumerateObject())
                {
                    CheckReferences(file, entry.Value, baseUri, $"{at}/{Escape(entry.Name)}", registry);
                }
            }
        }
    }

    private void CheckExamples(string file, JsonElement root, JsonSchemaDocument document)
    {
        if (!root.TryGetProperty("examples", out JsonElement examples) || examples.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        int index = 0;
        foreach (JsonElement example in examples.EnumerateArray())
        {
            JsonSchemaEvaluationResult result;
            try
            {
                result = document.Evaluate(example, _evaluationOptions);
            }
            catch (JsonSchemaException exception)
            {
                Report(file, $"/examples/{index}: evaluation failed ({exception.Code}): {exception.Message}");
                index++;
                continue;
            }

            if (!result.IsValid)
            {
                // Basic output lists each failing keyword and every keyword above it. Report the
                // deepest only: they say what is wrong, and the ones above repeat it.
                foreach (JsonSchemaEvaluationResult error in result.Errors)
                {
                    if (error.Error is not null && !HasDeeperError(result.Errors, error))
                    {
                        Report(file, $"/examples/{index}{error.InstanceLocation} fails {error.KeywordLocation}: {error.Error}");
                    }
                }
            }

            index++;
        }
    }

    private static bool HasDeeperError(IReadOnlyList<JsonSchemaEvaluationResult> errors, JsonSchemaEvaluationResult error)
    {
        string location = error.KeywordLocation.ToString() + "/";
        foreach (JsonSchemaEvaluationResult other in errors)
        {
            if (!ReferenceEquals(other, error)
                && other.Error is not null
                && other.KeywordLocation.ToString().StartsWith(location, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private void Report(string file, string message)
    {
        _diagnostics.Add(new SchemaDiagnostic(file, message));
    }

    private static string Display(string pointer)
    {
        return pointer.Length == 0 ? "#" : "#" + pointer;
    }

    private static string Escape(string name)
    {
        return name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9.-]*\\.json$", RegexOptions.CultureInvariant)]
    private static partial Regex FileNamePattern();
}
