using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Documents.Orm;

/// <summary>
/// Describes an entity class and the documents that store it.
/// </summary>
public sealed class DocumentOrmEntity : IOrmEntity
{
    internal DocumentOrmEntity(IOrmEntity declaration)
    {
        Declaration = declaration;
    }

    /// <inheritdoc />
    public Type Type => Declaration.Type;

    /// <inheritdoc />
    public string Name => Declaration.Name;

    /// <inheritdoc cref="IOrmEntity.BaseEntity" />
    public DocumentOrmEntity? BaseEntity { get; internal set; }

    /// <inheritdoc />
    public IReadOnlyList<IOrmEntityMember> Values => Declaration.Values;

    /// <inheritdoc />
    public IReadOnlyList<IOrmEntityMember> Key { get; internal set; } = [];

    /// <inheritdoc />
    public IOrmEntityMember? Version => Declaration.Version;

    /// <inheritdoc cref="IOrmEntity.Navigations" />
    public IReadOnlyList<DocumentOrmNavigation> Navigations { get; internal set; } = [];

    /// <summary>
    /// Gets the collection with the documents. Documents of other classes can be in it too.
    /// </summary>
    public DocumentOrmCollection Collection { get; internal set; } = null!;

    /// <summary>
    /// Gets the fields of a document. The fields of the values come first, in the order of <see cref="Values"/>.
    /// </summary>
    public IReadOnlyList<DocumentOrmField> Fields { get; internal set; } = [];

    /// <summary>
    /// Gets the field that tells the documents of this class from the others in the collection, or <see langword="null"/>
    /// without <c>HasDiscriminator</c>.
    /// </summary>
    public DocumentOrmField? Discriminator { get; internal set; }

    /// <summary>
    /// Gets what every document of this class has in the field <see cref="Discriminator"/>.
    /// </summary>
    public object? DiscriminatorValue { get; internal set; }

    IOrmEntity? IOrmEntity.BaseEntity => BaseEntity;

    IReadOnlyList<IOrmEntityNavigation> IOrmEntity.Navigations => Navigations;

    IReadOnlyList<IOrmStoreObject> IOrmEntity.StoreObjects => [Collection];

    /// <summary>
    /// Gets what the application declared. The builder knows the chosen name by this object.
    /// </summary>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal IOrmEntity Declaration { get; }

    /// <summary>
    /// Gets the fields of the key in the order of its parts.
    /// </summary>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal IReadOnlyList<DocumentOrmField> KeyFields => [.. Key.Select(part => Fields.First(stored => stored.Member == part || stored.Navigation == part))];

    /// <inheritdoc />
    public override string ToString() => Name;
}
