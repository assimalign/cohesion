using System.Collections.Generic;
using System.Linq;
using System.Text;

using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Documents.Orm.Internal;

/// <summary>
/// Writes the key of an entity as the id of its document, and reads it from there.
/// </summary>
/// <remarks>
/// A document refers to another one by its id. Only an id can be joined, and an id is always a text.
/// </remarks>
internal sealed class DocumentKey
{
    private const char separator = '|';
    private const char escape = '\\';

    public DocumentKey(IReadOnlyList<StoredType> parts)
    {
        Parts = parts;
    }

    public IReadOnlyList<StoredType> Parts { get; }

    /// <summary>
    /// Writes a key as an id: its only part as it is, or all parts with a separator between them.
    /// </summary>
    /// <param name="key">The stored key.</param>
    /// <returns>The id.</returns>
    public string Write(EntityKey key)
    {
        string[] texts = [.. Parts.Zip(key.Parts, (type, part) => type.ToText(part))];
        return texts is [var only] ? only : string.Join(separator, texts.Select(text => text.Replace(@"\", @"\\").Replace("|", @"\|")));
    }

    /// <summary>
    /// Reads a key from an id.
    /// </summary>
    /// <param name="id">The id.</param>
    /// <returns>
    /// The key, or <see langword="null"/> when the id is not the one that <see cref="Write"/> has for a key. Two documents
    /// could otherwise be the same entity.
    /// </returns>
    public EntityKey? Read(string id)
    {
        string[] texts = Parts.Count == 1 ? [id] : Split(id);
        object[] parts = [.. Parts.Zip(texts, (type, text) => type.TryReadText(text, out object? part) ? part : null).OfType<object>()];
        EntityKey key = new(parts);
        return parts.Length == Parts.Count && texts.Length == Parts.Count && Write(key) == id ? key : null;
    }

    private static string[] Split(string id)
    {
        List<string> texts = [];
        StringBuilder text = new();
        for (int i = 0; i < id.Length; i++)
        {
            if (id[i] == separator)
            {
                texts.Add(text.ToString());
                text.Clear();
            }
            else
            {
                text.Append(id[i] == escape && i + 1 < id.Length ? id[++i] : id[i]);
            }
        }

        return [.. texts, text.ToString()];
    }
}
