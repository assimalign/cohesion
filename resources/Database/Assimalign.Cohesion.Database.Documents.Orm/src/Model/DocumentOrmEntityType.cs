using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Documents.Orm;

/// <summary>
/// Describes an entity class and the documents that store it.
/// </summary>
public sealed class DocumentOrmEntityType : IOrmEntityType
{
    internal DocumentOrmEntityType(DocumentOrmModel model, IOrmEntityType declaration)
    {
        Model = model;
        Declaration = declaration;
    }

    /// <inheritdoc />
    public Type Type => Declaration.Type;

    /// <inheritdoc />
    public string Name => Declaration.Name;

    /// <inheritdoc cref="IOrmType.Model" />
    public DocumentOrmModel Model { get; }

    /// <inheritdoc cref="IOrmEntityType.BaseType" />
    public DocumentOrmEntityType? BaseType { get; internal set; }

    /// <inheritdoc />
    public IReadOnlyList<IOrmTypeMember> Members => Declaration.Members;

    /// <inheritdoc />
    public IReadOnlyList<IOrmTypeMember> Values => Declaration.Values;

    /// <inheritdoc />
    public IReadOnlyList<IOrmTypeMember> Key { get; internal set; } = [];

    /// <inheritdoc />
    public IOrmTypeMember? Version => Declaration.Version;

    /// <inheritdoc cref="IOrmEntityType.Navigations" />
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

    IOrmModel IOrmType.Model => Model;

    IOrmEntityType? IOrmEntityType.BaseType => BaseType;

    IReadOnlyList<IOrmEntityNavigation> IOrmEntityType.Navigations => Navigations;

    /// <summary>
    /// Gets what the application declared. The builder knows the chosen name by this object.
    /// </summary>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal IOrmEntityType Declaration { get; }

    /// <summary>
    /// Gets the fields of the key in the order of its parts.
    /// </summary>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal IReadOnlyList<DocumentOrmField> KeyFields => [.. Key.Select(part => Fields.First(stored => stored.Member == part || stored.Navigation == part))];

    /// <inheritdoc />
    public override string ToString() => Name;
}
