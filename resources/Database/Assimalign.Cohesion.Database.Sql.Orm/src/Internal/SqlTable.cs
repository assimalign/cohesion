using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

internal sealed class SqlTable
{
    public SqlTable(string name, IOrmEntityType? entity, IReadOnlyList<SqlColumn> values)
    {
        Name = name;
        Entity = entity;
        Values = values;
    }

    public string Name { get; }

    /// <summary>
    /// Gets the entity, or <see langword="null"/> for a join table.
    /// </summary>
    public IOrmEntityType? Entity { get; }

    public IReadOnlyList<SqlColumn> Values { get; }

    // A second table repeats the key columns without storing the values a second time.
    public IReadOnlyList<SqlColumn> KeyColumns { get; init; } = [];

    public bool IsSecond => KeyColumns.Count > 0;

    public IOrmEntityNavigation? SharedKey => Key is [var key] ? ForeignKeys.Find(reference => reference.Table != this
        && reference.Column.Equals(key, StringComparison.OrdinalIgnoreCase)
        && reference.Table.Name.Equals(Name, StringComparison.OrdinalIgnoreCase))?.Navigation : null;

    public List<SqlForeignKey> ForeignKeys { get; } = [];

    public IReadOnlyList<string> Key { get; set; } = [];

    /// <summary>
    /// Gets or sets the place among the tables, where a table comes after those it refers to. Classes with the same table
    /// share its place.
    /// </summary>
    public int Place { get; set; }

    public SqlColumn GetColumn(IOrmTypeMember value) => Values.First(column => column.Value == value);

    public SqlColumn? FindColumn(string name) => Values.FirstOrDefault(column => column.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public override string ToString()
    {
        var columns = KeyColumns.Select(column => column.Name).Concat(Values.Select(column => column.ToString()));
        var references = ForeignKeys.Select(key => $"{key.Column} -> {key.Table.Name}");
        return $"{Name} ({string.Join(", ", columns.Concat(references))}) key ({string.Join(", ", Key)})";
    }
}
