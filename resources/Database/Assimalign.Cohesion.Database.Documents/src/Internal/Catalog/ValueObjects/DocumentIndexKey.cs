using System;

namespace Assimalign.Cohesion.Database.Documents.Internal;

/// <summary>
/// A normalized scalar path or DISTINCT array projection owned by the catalog.
/// </summary>
/// <remarks>
/// Array variable names are removed by binding. Element paths are relative to one element.
/// An empty element path denotes the element itself. No engine expression or callback is persisted.
/// </remarks>
internal sealed record DocumentIndexKey
{
    private DocumentIndexKey(string path, string? arraySource, DocumentIndexPredicate? when)
    {
        Path = path;
        ArraySource = arraySource;
        When = when;
    }

    /// <summary>
    /// An array projection is relative to one element. A scalar path is relative to the document.
    /// </summary>
    public string Path { get; }
    /// <summary>
    /// A scalar key has no array source.
    /// </summary>
    public string? ArraySource { get; }
    /// <summary>
    /// A null filter includes every element.
    /// </summary>
    public DocumentIndexPredicate? When { get; }

    /// <summary>
    /// Scalar keys use the lossless dotted or bracketed document path.
    /// </summary>
    /// <exception cref="ArgumentException">The path is empty or invalid.</exception>
    public static DocumentIndexKey Scalar(string path)
    {
        DocumentIndexKeys.ValidatePath(path);
        return new DocumentIndexKey(path, null, null);
    }

    /// <summary>
    /// A DISTINCT array key admits an element only when the optional WHEN predicate evaluates to TRUE.
    /// </summary>
    /// <exception cref="ArgumentException">The source or element path is invalid.</exception>
    public static DocumentIndexKey DistinctArray(string sourcePath, string elementPath = "", DocumentIndexPredicate? when = null)
    {
        DocumentIndexKeys.ValidatePath(sourcePath);
        ArgumentNullException.ThrowIfNull(elementPath);
        if (elementPath.Length != 0) { DocumentIndexKeys.ValidatePath(elementPath); }
        return new DocumentIndexKey(elementPath, sourcePath, when);
    }
}
