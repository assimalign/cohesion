using System;
using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm;

/// <summary>
/// Describes an entity class and the entries that store it.
/// </summary>
public sealed class KeyValueOrmEntityType : IOrmEntityType
{
    internal KeyValueOrmEntityType(KeyValueOrmModel model, IOrmEntityType declaration)
    {
        Model = model;
        Declaration = declaration;
    }

    /// <inheritdoc />
    public Type Type => Declaration.Type;

    /// <inheritdoc />
    public string Name => Declaration.Name;

    /// <inheritdoc cref="IOrmType.Model" />
    public KeyValueOrmModel Model { get; }

    /// <inheritdoc />
    public IReadOnlyList<IOrmTypeMember> Members => Declaration.Members;

    /// <inheritdoc />
    public IReadOnlyList<IOrmTypeMember> Values => Declaration.Values;

    /// <inheritdoc />
    public IReadOnlyList<IOrmTypeMember> Key { get; internal set; } = [];

    /// <inheritdoc />
    public IOrmTypeMember? Version => Declaration.Version;

    /// <inheritdoc cref="IOrmEntityType.Navigations" />
    public IReadOnlyList<KeyValueOrmNavigation> Navigations { get; internal set; } = [];

    /// <summary>
    /// Gets how the key of an entry is written, such as <c>carts/{id}/items/{sku}</c>. A parent comes before its children.
    /// </summary>
    public string KeyPattern { get; internal set; } = "";

    /// <summary>
    /// Gets the property of each value in the JSON object of an entry, in the order of <see cref="Values"/>.
    /// </summary>
    public IReadOnlyList<KeyValueOrmProperty> Properties { get; internal set; } = [];

    IOrmModel IOrmType.Model => Model;

    // No entry stores a class together with its base class.
    IOrmEntityType? IOrmEntityType.BaseType => null;

    IReadOnlyList<IOrmEntityNavigation> IOrmEntityType.Navigations => Navigations;

    /// <summary>
    /// Gets what the application declared. The builder knows the chosen name by this object.
    /// </summary>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal IOrmEntityType Declaration { get; }

    /// <summary>
    /// Gets the name of the entries, which follows the key of the parent if there is one.
    /// </summary>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal string Segment { get; set; } = "";

    /// <inheritdoc />
    public override string ToString() => Name;
}
