using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial record EntitySlot
{
    private readonly string[] _names = [];

    /// <summary>
    /// Gets the collection with the documents.
    /// </summary>
    public required string Collection { get; init; }

    /// <summary>
    /// Gets where a document has the value, such as <c>info.givenName</c>.
    /// </summary>
    public required string Field
    {
        get;
        init
        {
            field = value;
            _names = value.Split('.');
        }
    }

    /// <summary>
    /// Gets the text that leads from a document to the value in a query.
    /// </summary>
    public string Access => GetAccess(Field);

    public partial string Place => $"{Collection}.{Field}";

    /// <summary>
    /// Forms the text that leads from a document to one of its fields in a query.
    /// </summary>
    /// <param name="field">The field, such as <c>info.givenName</c>.</param>
    /// <returns>The text, such as <c>."info"."givenName"</c>.</returns>
    public static string GetAccess(string field) => string.Concat(field.Split('.').Select(name => $".{QueryStatement.Quote(name)}"));

    /// <summary>
    /// Reads the value from a document.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <returns>The stored value, or <see langword="null"/> when the document has none.</returns>
    /// <exception cref="InvalidOperationException">The stored type cannot hold what the document has.</exception>
    public object? Read(JsonElement document)
    {
        foreach (string name in _names)
        {
            if (document.ValueKind != JsonValueKind.Object || !document.TryGetProperty(name, out document))
            {
                return null;
            }
        }

        return Mapping.Stored.TryRead(document, out object? value) ? value : throw CreateInvalid(document.ValueKind);
    }

    public InvalidOperationException CreateInvalid(object found) => new(string.Format(CultureInfo.CurrentCulture, ErrorMessages.StoredValueInvalid,
        this, Mapping.Stored.Type.Name, found));
}
