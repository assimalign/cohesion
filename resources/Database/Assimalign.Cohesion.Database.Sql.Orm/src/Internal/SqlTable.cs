using System;
using System.Collections.Generic;
using System.Globalization;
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

    public IOrmEntityNavigation? SharedKey => Key is [var key] ? ForeignKeys.Find(reference => reference.Table != this
        && reference.Column.Equals(key, StringComparison.OrdinalIgnoreCase)
        && reference.Table.Name.Equals(Name, StringComparison.OrdinalIgnoreCase))?.Navigation : null;

    public List<SqlForeignKey> ForeignKeys { get; } = [];

    public IReadOnlyList<string> Key { get; set; } = [];

    public SqlColumn GetColumn(IOrmTypeMember value) => Values.First(column => column.Value == value);

    public SqlColumn? FindColumn(string name) => Values.FirstOrDefault(column => column.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public static void EnsureCompatible(IEnumerable<SqlTable> tables)
    {
        foreach (var place in tables.GroupBy(table => table.Name, StringComparer.OrdinalIgnoreCase))
        {
            // A join has already checked the set of columns against any association class.
            SqlTable first = place.First();
            if (place.FirstOrDefault(table => table.Entity is not null && !first.Key.SequenceEqual(table.Key, StringComparer.OrdinalIgnoreCase)) is { } other)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.TableKeyDiffers,
                    first.Entity!.Type.Name, other.Entity!.Type.Name, place.Key, string.Join(", ", first.Key), string.Join(", ", other.Key)));
            }

            foreach (var column in place.SelectMany(table => table.GetColumns()).GroupBy(use => use.Column.Name, StringComparer.OrdinalIgnoreCase))
            {
                var types = column.DistinctBy(use => use.Column.StoredType.IsEnum ? typeof(Enum) : use.Column.StoredType);
                if (types.ToArray() is [var (one, left), var (two, right), ..])
                {
                    throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ColumnTypeDiffers,
                        one, two, right.Name, place.Key, left.StoredType.Name, right.StoredType.Name));
                }

                // Only explicit SQL types constrain the column.
                var declared = column.Where(use => use.Column.Type is not null);
                if (declared.DistinctBy(use => use.Column.Type, StringComparer.OrdinalIgnoreCase).ToArray() is [var (owner, a), var (another, b), ..])
                {
                    throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ColumnSqlTypeDiffers,
                        owner, another, b.Name, place.Key, a.Type, b.Type));
                }
            }
        }
    }

    private IEnumerable<(string Owner, SqlColumn Column)> GetColumns()
    {
        foreach (var column in Values.Concat(KeyColumns))
        {
            yield return (Entity!.Type.Name, column);
        }

        // A property that holds a foreign key already declares the column's type.
        foreach (var key in ForeignKeys.Where(key => FindColumn(key.Column) is null))
        {
            yield return (Entity?.Type.Name ?? key.Navigation.Source.Type.Name, key.TargetColumn with { Name = key.Column });
        }
    }

    public override string ToString()
    {
        var columns = KeyColumns.Select(column => column.Name).Concat(Values.Select(column => column.ToString()));
        var references = ForeignKeys.Select(key => $"{key.Column} -> {key.Table.Name}");
        return $"{Name} ({string.Join(", ", columns.Concat(references))}) key ({string.Join(", ", Key)})";
    }
}
