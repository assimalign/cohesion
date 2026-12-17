using System.Globalization;
using Assimalign.Cohesion.Database.Types;

using Assimalign.Cohesion.Database.Documents.Protocol;

namespace Assimalign.Cohesion.Database.Documents.Catalog;

/// <summary>A document index constraint refused a write or an index build.</summary>
public sealed class DocumentConstraintViolationException : DatabaseException
{
    private DocumentConstraintViolationException(string indexName, string? collectionName, string? path, string code, string message)
        : base(message, [new Diagnostic { Code = code, Message = message, Severity = DiagnosticSeverity.Error }])
    { IndexName = indexName; CollectionName = collectionName; Path = path; }

    /// <summary>Gets the index that refused the operation.</summary>
    public string IndexName { get; }
    /// <summary>Gets the collection, when the refusal concerns a duplicate key.</summary>
    public string? CollectionName { get; }
    /// <summary>Gets the path containing a non-scalar UNIQUE component, when applicable.</summary>
    public string? Path { get; }
    /// <summary>Gets PostgreSQL's unique-violation SQLSTATE, or null for an invalid component.</summary>
    public string? SqlState => Path is null ? "23505" : null;

    internal static DocumentConstraintViolationException Duplicate(string index, string collection, string key, string holderId, string duplicateId)
    {
        // Leave whole byte pairs in the hexadecimal prefix and room for the ellipsis.
        const int maxKeyCharacters = 128;
        if (key.Length > maxKeyCharacters) { key = key[..(maxKeyCharacters - 2)] + "…"; }
        return new(index, collection, null, "CD03020", string.Format(CultureInfo.CurrentCulture,
            ErrorMessages.UniqueIndexViolation, index, collection, key, holderId, duplicateId));
    }

    internal static DocumentConstraintViolationException NonScalar(string index, string path)
        => new(index, null, path, "CD02021", string.Format(CultureInfo.CurrentCulture, ErrorMessages.UniqueIndexNonScalar, index, path));
}
