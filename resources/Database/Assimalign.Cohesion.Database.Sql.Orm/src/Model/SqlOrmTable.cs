using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

using Assimalign.Cohesion.Database.Sql.Orm.Internal;
using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm;

/// <summary>
/// Describes a table as far as the model uses it.
/// </summary>
public sealed class SqlOrmTable : IOrmStoreObject
{
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly List<SqlOrmEntity> _entities = [];

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly List<SqlOrmColumn> _columns = [];

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly List<SqlOrmForeignKey> _foreignKeys = [];

    internal SqlOrmTable(SqlTableName fullName)
    {
        FullName = fullName;
        Entities = _entities.AsReadOnly();
        Columns = _columns.AsReadOnly();
        ForeignKeys = _foreignKeys.AsReadOnly();
    }

    /// <summary>
    /// Gets the name of the table in the database.
    /// </summary>
    public string Name => FullName.Name;

    /// <summary>
    /// Gets the schema of the table, or <see langword="null"/> when the model names none and the database uses its default one.
    /// </summary>
    public string? Schema => FullName.Schema;

    /// <summary>
    /// Gets the entities with values in this table: usually one, several when they share each row, and none for a join table.
    /// </summary>
    public IReadOnlyList<SqlOrmEntity> Entities { get; }

    /// <summary>
    /// Gets each column once.
    /// </summary>
    public IReadOnlyList<SqlOrmColumn> Columns { get; }

    /// <summary>
    /// Gets the columns of the key in their order.
    /// </summary>
    public IReadOnlyList<SqlOrmColumn> Key { get; internal set; } = [];

    /// <summary>
    /// Gets the foreign keys, one for each column.
    /// </summary>
    public IReadOnlyList<SqlOrmForeignKey> ForeignKeys { get; }

    IReadOnlyList<IOrmStoreMember> IOrmStoreObject.Members => Columns;

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal SqlTableName FullName { get; }

    /// <summary>
    /// Gets or sets the place among the tables, where a table comes after those it refers to.
    /// </summary>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal int Place { get; set; }

    /// <inheritdoc />
    public override string ToString()
    {
        // The column of a foreign key without a property is only listed as a foreign key.
        var columns = Columns.Where(column => column.Member is not (null or IOrmEntityNavigation)).Select(column => column.ToString());
        return $"{FullName} ({string.Join(", ", columns.Concat(ForeignKeys.Select(key => key.ToString())))}) key ({string.Join(", ", Key.Select(column => column.Name))})";
    }

    internal void Add(SqlOrmEntity entity) => _entities.Add(entity);

    internal void Add(SqlOrmForeignKey key) => _foreignKeys.Add(key);

    // A foreign key can have the column of a property, and entities that share a row also share the column of the key.
    internal SqlOrmColumn GetOrAddColumn(string name, string? type, IOrmEntityMember? member)
    {
        SqlOrmColumn? column = _columns.Find(column => column.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (column is null)
        {
            column = new SqlOrmColumn(this, name, type, member);
            _columns.Add(column);
        }

        return column;
    }
}
