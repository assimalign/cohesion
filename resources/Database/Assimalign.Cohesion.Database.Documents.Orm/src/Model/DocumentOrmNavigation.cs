using System;
using System.Diagnostics;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Documents.Orm;

/// <summary>
/// Describes one direction of a relationship and the field that connects the documents.
/// </summary>
public sealed class DocumentOrmNavigation : IOrmEntityNavigation
{
    internal DocumentOrmNavigation(IOrmEntityNavigation declaration, DocumentOrmEntity source, DocumentOrmEntity target)
    {
        Declaration = declaration;
        Source = source;
        Target = target;
    }

    /// <inheritdoc />
    public string Name => Declaration.Name;

    /// <inheritdoc cref="IOrmEntityNavigation.Source" />
    public DocumentOrmEntity Source { get; }

    /// <inheritdoc cref="IOrmEntityNavigation.Target" />
    public DocumentOrmEntity Target { get; }

    /// <inheritdoc cref="IOrmEntityNavigation.Inverse" />
    public DocumentOrmNavigation Inverse { get; internal set; } = null!;

    /// <inheritdoc />
    public bool IsCollection => Declaration.IsCollection;

    /// <inheritdoc />
    public bool IsOnDependent => Declaration.IsOnDependent;

    /// <inheritdoc />
    public bool IsRequired => Declaration.IsRequired;

    /// <inheritdoc />
    public bool IsShadow => Declaration.IsShadow;

    /// <summary>
    /// Gets the field with the key of the related document, or with an array of keys when the relationship is many-to-many.
    /// It is in the documents of one side only, and both directions have the same one.
    /// </summary>
    public DocumentOrmField Field { get; internal set; } = null!;

    Type IOrmEntityMember.Type => Target.Type;

    Type? IOrmEntityMember.StoredType => null;

    IOrmEntity IOrmEntityNavigation.Source => Source;

    IOrmEntity IOrmEntityNavigation.Target => Target;

    IOrmEntityNavigation IOrmEntityNavigation.Inverse => Inverse;

    /// <summary>
    /// Gets what the application declared. The builder knows the chosen name by this object.
    /// </summary>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal IOrmEntityNavigation Declaration { get; }

    /// <inheritdoc />
    public override string ToString() => $"{Source}.{Name}";
}
