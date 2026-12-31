using System;
using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm;

/// <summary>
/// Describes an entity class and the entries that store it.
/// </summary>
public sealed class KeyValueOrmEntity : IOrmEntity
{
    internal KeyValueOrmEntity(IOrmEntity declaration)
    {
        Declaration = declaration;
    }

    /// <inheritdoc />
    public Type Type => Declaration.Type;

    /// <inheritdoc />
    public string Name => Declaration.Name;

    /// <inheritdoc />
    public IReadOnlyList<IOrmEntityMember> Values => Declaration.Values;

    /// <inheritdoc />
    public IReadOnlyList<IOrmEntityMember> Key { get; internal set; } = [];

    /// <inheritdoc />
    public IOrmEntityMember? Version => Declaration.Version;

    /// <inheritdoc cref="IOrmEntity.Navigations" />
    public IReadOnlyList<KeyValueOrmNavigation> Navigations { get; internal set; } = [];

    /// <summary>
    /// Gets the entry with the key and the values of the entity.
    /// </summary>
    public KeyValueOrmEntry Entry { get; internal set; } = null!;

    // No entry stores a class together with its base class.
    IOrmEntity? IOrmEntity.BaseEntity => null;

    IReadOnlyList<IOrmEntityNavigation> IOrmEntity.Navigations => Navigations;

    IReadOnlyList<IOrmStoreObject> IOrmEntity.StoreObjects => [Entry];

    /// <summary>
    /// Gets what the application declared. The builder knows the chosen name by this object.
    /// </summary>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal IOrmEntity Declaration { get; }

    /// <summary>
    /// Gets the name of the entries, which follows the key of the parent if there is one.
    /// </summary>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal string Segment { get; set; } = "";

    /// <inheritdoc />
    public override string ToString() => Name;
}
