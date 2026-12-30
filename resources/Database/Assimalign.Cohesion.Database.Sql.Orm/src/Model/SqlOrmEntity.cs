using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm;

/// <summary>
/// Describes an entity class and the tables that store it.
/// </summary>
public sealed class SqlOrmEntity : IOrmEntity
{
    internal SqlOrmEntity(IOrmEntity declaration)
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
    public IReadOnlyList<SqlOrmNavigation> Navigations { get; internal set; } = [];

    /// <summary>
    /// Gets the table with the key and the foreign keys of the entity. Another entity can share its rows.
    /// </summary>
    public SqlOrmTable Table => Tables[0];

    /// <summary>
    /// Gets every table with values of the entity: <see cref="Table"/> first, then those that <c>SplitToTable</c> declares.
    /// </summary>
    public IReadOnlyList<SqlOrmTable> Tables { get; internal set; } = [];

    /// <summary>
    /// Gets the column of each value, in the order of <see cref="Values"/>. A foreign key without a property is not
    /// a value, and <see cref="SqlOrmNavigation.ForeignKey"/> has its column.
    /// </summary>
    public IReadOnlyList<SqlOrmColumn> Columns { get; internal set; } = [];

    // SQL stores no class together with its base class.
    IOrmEntity? IOrmEntity.BaseEntity => null;

    IReadOnlyList<IOrmEntityNavigation> IOrmEntity.Navigations => Navigations;

    IReadOnlyList<IOrmStoreObject> IOrmEntity.StoreObjects => Tables;

    /// <summary>
    /// Gets what the application declared. The builder knows the chosen name by this object.
    /// </summary>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal IOrmEntity Declaration { get; }

    /// <summary>
    /// Gets the foreign keys of this entity, also when another entity shares the table.
    /// </summary>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal IEnumerable<SqlOrmForeignKey> ForeignKeys => Navigations.Where(navigation => navigation.IsOnDependent).Select(navigation => navigation.ForeignKey!);

    /// <summary>
    /// Gets the columns of the key in the order of its parts.
    /// </summary>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal IReadOnlyList<SqlOrmColumn> KeyColumns
        => [.. Key.Select(part => part is SqlOrmNavigation reference ? reference.ForeignKey!.Column : GetColumn(part))];

    /// <summary>
    /// Gets the foreign key that makes this entity a part of a row that belongs to another entity.
    /// </summary>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal SqlOrmForeignKey? SharedKey => KeyColumns is [var key]
        ? ForeignKeys.FirstOrDefault(reference => reference.Column == key && reference.Navigation.Target != this && reference.Navigation.Target.Table == Table)
        : null;

    /// <inheritdoc />
    public override string ToString() => Name;

    internal SqlOrmColumn GetColumn(IOrmEntityMember value) => Columns[Values.Index().First(item => item.Item == value).Index];
}
