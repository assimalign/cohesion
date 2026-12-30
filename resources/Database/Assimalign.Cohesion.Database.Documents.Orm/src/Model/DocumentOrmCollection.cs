using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Documents.Orm;

/// <summary>
/// Describes a collection of documents.
/// </summary>
public sealed class DocumentOrmCollection : IOrmStoreObject
{
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly List<DocumentOrmEntity> _entities = [];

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
    public IReadOnlyList<DocumentOrmEntity> Entities { get; }

    /// <summary>
    /// Gets the fields of all documents in this collection. What a class inherits from another one here is listed once.
    /// Unrelated classes have fields of their own, also under the same name.
    /// </summary>
    public IReadOnlyList<DocumentOrmField> Fields { get; internal set; } = [];

    IReadOnlyList<IOrmStoreMember> IOrmStoreObject.Members => Fields;

    /// <inheritdoc />
    public override string ToString() => Name;

    internal void Add(DocumentOrmEntity entity) => _entities.Add(entity);
}
