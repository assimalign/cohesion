using System.Collections.Generic;
using System.Diagnostics;

namespace Assimalign.Cohesion.Database.Documents.Orm;

/// <summary>
/// Describes a collection of documents.
/// </summary>
public sealed class DocumentOrmCollection
{
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly List<DocumentOrmEntityType> _entities = [];

    internal DocumentOrmCollection(string name)
    {
        Name = name;
        Entities = _entities.AsReadOnly();
    }

    /// <summary>
    /// Gets the name of the collection in the database.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the entities whose documents are in this collection, in the order of their declaration.
    /// </summary>
    public IReadOnlyList<DocumentOrmEntityType> Entities { get; }

    /// <inheritdoc />
    public override string ToString() => Name;

    internal void Add(DocumentOrmEntityType entity) => _entities.Add(entity);
}
