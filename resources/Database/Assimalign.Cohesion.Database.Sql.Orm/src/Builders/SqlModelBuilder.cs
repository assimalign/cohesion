using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Orm.Internal;
using Assimalign.Cohesion.Database.Sql.Orm.Internal;
using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm;

/// <summary>
/// Declares SQL tables, columns, foreign keys and join tables.
/// </summary>
/// <remarks>
/// The model describes tables that exist, and it does not create them. By default a table is named after its class
/// without the <c>Entity</c> suffix and a column after the path to its value (<c>InfoSurname</c>). A foreign key
/// is the stored property named after the relationship or the related entity (<c>UserId</c>), or else a column
/// of its own named after the relationship. A join table is named after both entities in alphabetical order
/// (<c>PostTag</c>).
/// </remarks>
public sealed class SqlModelBuilder : OrmModelBuilder
{
    private readonly Dictionary<IOrmTypeMember, string> _columnTypes = [];
    private readonly List<(IOrmEntityType Entity, SqlSplitTableBuilder Table)> _splitTables = [];

    /// <summary>
    /// Initializes a builder for SQL tables, columns, foreign keys and join tables.
    /// </summary>
    public SqlModelBuilder()
    {
    }

    /// <summary>
    /// Stores the entity in the same place as its base class when the base is declared too,
    /// or else in a place named after the class.
    /// </summary>
    /// <typeparam name="TEntity">The entity class.</typeparam>
    /// <param name="configure">Optional declarations for the key, discriminator, values and relationships.</param>
    /// <exception cref="InvalidOperationException">The entity is already declared, a base class is declared late, an inherited property is missing or has a different type, or the model is built.</exception>
    public void Table<TEntity>(Action<SqlTableBuilder<TEntity>>? configure = null)
        where TEntity : class, IOrmEntity<TEntity>
        => AddTable(name: null, configure);

    /// <summary>
    /// Declares an entity with the selected table name.
    /// </summary>
    /// <remarks>
    /// A class with a name of its own is stored apart from its base and declares its own key and relationships.
    /// Leave the name out or repeat the name given to the base to store both in one place.
    /// Several classes can share a name. Each concrete class then needs <c>HasDiscriminator</c>.
    /// Two classes in a one-to-one relationship in the same table share a row and need no discriminator
    /// when the key of one is the foreign key to the other, as in <c>HasForeignKey&lt;ProfileEntity&gt;("Id")</c>.
    /// </remarks>
    /// <typeparam name="TEntity">The entity class.</typeparam>
    /// <param name="name">The table name in the database.</param>
    /// <param name="configure">Optional declarations for the key, discriminator, values and relationships.</param>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException">The name is empty or white space.</exception>
    /// <exception cref="InvalidOperationException">The entity is already declared, a base class is declared late, an inherited property is missing or has a different type, or the model is built.</exception>
    public void Table<TEntity>(string name, Action<SqlTableBuilder<TEntity>>? configure = null)
        where TEntity : class, IOrmEntity<TEntity>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        AddTable(name, configure);
    }

    /// <summary>
    /// Builds the database layout from the validated entity declarations.
    /// </summary>
    /// <param name="model">The validated model of classes and relationships.</param>
    /// <returns>The model with SQL tables, columns, foreign keys and join tables.</returns>
    /// <exception cref="InvalidOperationException">Keys, foreign keys or split tables are invalid, a table has conflicting declarations, or its entities cannot be distinguished.</exception>
    protected override IOrmModel CreateModel(IOrmModel model)
    {
        List<SqlTable> tables = [];
        Dictionary<IOrmEntityType, SqlTable> primary = [];
        foreach (IOrmEntityType entity in model.Entities)
        {
            IOrmTypeMember? discriminator = GetDiscriminator(entity, out object? value);
            var members = discriminator is null ? entity.Values : entity.Values.Union([discriminator]);
            var moved = GetSplitTables(entity).SelectMany(split => split.Values);
            var remaining = members.Except(moved).ToArray();
            EnsureUniqueNames(entity, remaining, StoredName, StringComparer.OrdinalIgnoreCase);
            SqlTable table = new(GetName(entity, name => name), entity,
                [.. remaining.Select(member => CreateColumn(member, StoredName(member), member == discriminator ? value : null))]);
            primary.Add(entity, table);
            tables.Add(table);
            tables.AddRange(CreateSplitTables(entity, table));
        }

        // A foreign key can refer to a table declared later. A join can in turn use that foreign key.
        foreach (SqlTable table in primary.Values)
        {
            AddForeignKeys(model, table, primary);
        }

        foreach (var place in primary.Values.GroupBy(table => table.Name, StringComparer.OrdinalIgnoreCase))
        {
            CheckSharedRows(place, primary);
        }

        AddJoins(model, tables, primary);
        SqlTable.EnsureCompatible(tables);
        return new SqlModel(model, tables.AsReadOnly());
    }

    internal static bool IsManyToMany(IOrmEntityNavigation navigation) => navigation.IsCollection && navigation.Inverse.IsCollection;

    internal void CheckMutable() => EnsureNotBuilt();

    internal void SetColumnType(IOrmTypeMember value, string sqlType) => _columnTypes[value] = sqlType;

    internal IEnumerable<SqlSplitTableBuilder> GetSplitTables(IOrmEntityType entity)
    {
        var own = GetOwnSplitTables(entity);
        return entity.BaseType is { } parent ? GetSplitTables(parent).Concat(own) : own;
    }

    internal void AddSplitTable(IOrmEntityType entity, SqlSplitTableBuilder table) => _splitTables.Add((entity, table));

    private static string Describe(IOrmEntityNavigation navigation) => $"{navigation.Source.Type.Name}.{navigation.Name}";

    private static string GetColumnName(string path) => path.Replace(".", "", StringComparison.Ordinal);

    // CategoryId already names Category, so its reference column stays CategoryId instead of CategoryCategoryId.
    private static string GetReferenceColumnName(string reference, string property)
        => property.StartsWith(reference, StringComparison.OrdinalIgnoreCase) ? property : reference + property;

    private string StoredName(IOrmTypeMember value) => GetName(value) ?? GetColumnName(value.Name);

    private static string? RepeatedColumnName(IEnumerable<string> names)
    {
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        return names.FirstOrDefault(name => !seen.Add(name));
    }

    private SqlColumn CreateColumn(IOrmTypeMember member, string name, object? discriminatorValue = null)
        => new(name, _columnTypes.GetValueOrDefault(member), member, discriminatorValue);

    private IEnumerable<SqlSplitTableBuilder> GetOwnSplitTables(IOrmEntityType entity)
        => _splitTables.Where(split => split.Entity == entity).Select(split => split.Table);

    private IEnumerable<SqlTable> CreateSplitTables(IOrmEntityType entity, SqlTable primary)
    {
        // Inherited tables were emitted with their owner, including its default key column names.
        var splits = GetOwnSplitTables(entity).ToArray();
        string type = entity.Type.Name;
        if (splits.Length > 0 && entity.Key.OfType<IOrmEntityNavigation>().FirstOrDefault() is { } reference)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.SplitKeyRelationship, type, reference.Name));
        }

        if (RepeatedColumnName(GetSplitTables(entity).Select(split => split.Name).Prepend(primary.Name)) is { } taken)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.SplitTableRepeated, type, taken));
        }

        foreach (SqlSplitTableBuilder split in splits)
        {
            if (GetDiscriminator(entity, out _) is { } discriminator && split.Values.Contains(discriminator))
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DiscriminatorInSplitTable,
                    type, discriminator.Name, split.Name));
            }

            if (split.Values.FirstOrDefault(entity.Key.Contains) is { } selected)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.SplitKeySelected, type, selected.Name, split.Name));
            }

            IReadOnlyList<string> key = split.KeyColumns.Count > 0 ? split.KeyColumns
                : [.. entity.Key.Select(value => GetReferenceColumnName(entity.Name, GetColumnName(value.Name)))];
            if (key.Count != entity.Key.Count)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.SplitKeyCount,
                    type, entity.Key.Count, key.Count, split.Name));
            }

            string SplitName(IOrmTypeMember member) => GetName(member) ?? GetColumnName(split.GetPath(member));
            EnsureUniqueNames(entity, split.Values, SplitName, StringComparer.OrdinalIgnoreCase);
            SqlColumn[] columns = [.. split.Values.Select(value => CreateColumn(value, SplitName(value)))];
            if (RepeatedColumnName(columns.Select(column => column.Name).Concat(key)) is { } repeated)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.SplitKeyColumnRepeated,
                    type, split.Name, repeated));
            }

            yield return new SqlTable(split.Name, entity, columns)
            {
                Key = key,
                KeyColumns = [.. entity.Key.Zip(key, (member, name) => CreateColumn(member, name))]
            };
        }
    }

    private void AddForeignKeys(IOrmModel model, SqlTable table, Dictionary<IOrmEntityType, SqlTable> primary)
    {
        IOrmEntityType entity = table.Entity!;
        Dictionary<string, IOrmEntityNavigation> references = new(StringComparer.OrdinalIgnoreCase);
        foreach (IOrmEntityNavigation reference in entity.Navigations.Where(end => end.IsOnDependent))
        {
            IOrmTypeMember? property = ReferenceValue.Find(reference, GetName, StoredName, StringComparer.OrdinalIgnoreCase);
            SqlForeignKey key = CreateForeignKey(reference, property, primary[reference.Target]);
            IOrmEntityNavigation declared = model.Relationships.Contains(reference) ? reference : reference.Inverse;

            // Use the full path or explicit name because a second table can drop a prefix from its columns.
            // If only the column name identifies the property, prefer the first table when both have that column.
            property ??= table.Values.Select(column => column.Value).Concat(entity.Values)
                .FirstOrDefault(member => key.Column.Equals(StoredName(member), StringComparison.OrdinalIgnoreCase));
            if (property is { } value)
            {
                if (!entity.Values.Contains(value))
                {
                    throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DiscriminatorIsForeignKey,
                        key.Column, table.Name, Describe(declared)));
                }

                bool canHold = ReferenceValue.CanHold(reference, value, out var mismatch);
                if (mismatch is { } types)
                {
                    throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ForeignKeyTypeDiffers,
                        $"{entity.Type.Name}.{value.Name}", Describe(declared), types.Value.Name, reference.Target.Type.Name, types.Key.Name));
                }

                if (GetSplitTables(entity).FirstOrDefault(split => split.Values.Contains(value)) is { } moved)
                {
                    throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ForeignKeyInSplitTable,
                        entity.Type.Name, value.Name, reference.Target.Type.Name, moved.Name));
                }

                if (!canHold)
                {
                    throw RepeatedColumn($"{entity.Type.Name}.{value.Name}");
                }
            }

            if (!references.TryAdd(key.Column, declared))
            {
                throw RepeatedColumn(Describe(references[key.Column]));
            }

            InvalidOperationException RepeatedColumn(string other) => new(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ForeignKeyColumnRepeated, other, Describe(declared), key.Column, table.Name));

            table.ForeignKeys.Add(key);
        }

        table.Key = [.. GetKeyColumns(table).Select(part => part.Column.Name)];
        if (RepeatedColumnName(table.Key) is { } repeated)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.KeyColumnRepeated, entity.Type.Name, repeated));
        }
    }

    private SqlForeignKey CreateForeignKey(IOrmEntityNavigation reference, IOrmTypeMember? property, SqlTable target)
    {
        if (reference.Target.Key is not [IOrmTypeMember key] || key is IOrmEntityNavigation)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ForeignKeyTargetInvalid,
                reference.Source.Type.Name, reference.Target.Type.Name));
        }

        string defaultName = property?.Name ?? GetReferenceColumnName(reference.Name, GetColumnName(key.Name));
        string name = property is null ? GetName(reference) ?? defaultName : StoredName(property);
        return new SqlForeignKey(name, defaultName, reference, target, target.GetColumn(key));
    }

    private void CheckSharedRows(IGrouping<string, SqlTable> place, Dictionary<IOrmEntityType, SqlTable> primary)
    {
        // Classes that inherit the same reference compete for the same part of the row.
        var parts = place.ToLookup(table => table.SharedKey);
        foreach (var part in parts)
        {
            // Giving two halves of a single row different discriminators would force them into separate rows.
            foreach (var key in part.SelectMany(table => table.ForeignKeys))
            {
                var source = key.Navigation.Source;
                var target = key.Navigation.Target;
                if (!key.Navigation.Inverse.IsCollection && source != target && part.Contains(key.Table)
                    && source.BaseType is null && target.BaseType is null && source.Key.Count == 1 && key.Table.Key is [var id]
                    && GetDiscriminator(source, out _) is null && GetDiscriminator(target, out _) is null)
                {
                    throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.RowNotShared,
                        source.Type.Name, target.Type.Name, place.Key, id));
                }
            }

            EnsureDiscriminators(place.Key, part.Select(table => table.Entity!), StoredName, StringComparer.OrdinalIgnoreCase);
            if (part.Key is not { } reference)
            {
                continue;
            }

            // Both parts of a row read one value from a shared discriminator column.
            var other = parts[primary[reference.Target].SharedKey].SelectMany(table => table.Values)
                .Where(column => column.DiscriminatorValue is not null)
                .ToLookup(column => column.Name, column => column.DiscriminatorValue, StringComparer.OrdinalIgnoreCase);
            foreach (var table in part)
            {
                if (table.Values.FirstOrDefault(column => column.DiscriminatorValue is not null) is { } kind
                    && other.Contains(kind.Name) && !other[kind.Name].Contains(kind.DiscriminatorValue))
                {
                    throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.RowDiscriminatorDiffers,
                        table.Entity!.Type.Name, reference.Target.Type.Name, kind.DiscriminatorValue, kind.Name));
                }
            }
        }
    }

    private void AddJoins(IOrmModel model, List<SqlTable> tables, Dictionary<IOrmEntityType, SqlTable> primary)
    {
        Dictionary<string, IOrmEntityNavigation> joins = new(StringComparer.OrdinalIgnoreCase);
        foreach (IOrmEntityNavigation relationship in model.Relationships.Where(IsManyToMany))
        {
            IOrmEntityNavigation first = string.CompareOrdinal(relationship.Source.Name, relationship.Target.Name) <= 0
                ? relationship : relationship.Inverse;
            string name = GetName(relationship) ?? first.Source.Name + first.Target.Name;
            if (!joins.TryAdd(name, relationship))
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.JoinTableRepeated,
                    Describe(joins[name]), Describe(relationship), name));
            }

            SqlTable join = new(name, null, []);
            HashSet<string> columns = new(StringComparer.OrdinalIgnoreCase);
            // The columns for each entity take their names from the property on the other entity that leads to it.
            foreach (IOrmEntityNavigation reference in new[] { first.Inverse, first })
            {
                SqlTable target = primary[reference.Target];
                foreach (var (property, column) in GetKeyColumns(target))
                {
                    string key = GetReferenceColumnName(reference.Name, property);
                    if (!columns.Add(key))
                    {
                        throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.JoinColumnRepeated,
                            Describe(relationship), name, key));
                    }

                    join.ForeignKeys.Add(new SqlForeignKey(key, key, reference, target, column));
                }
            }

            // The join names are already unique, so any table with this name belongs to an entity.
            if (tables.Find(table => table.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && !columns.SetEquals(table.Key)) is { } taken)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.JoinTableTaken,
                    Describe(relationship), name, taken.Entity!.Type.Name));
            }

            join.Key = [.. join.ForeignKeys.Select(key => key.Column)];
            tables.Add(join);
        }
    }

    private static IEnumerable<(string Property, SqlColumn Column)> GetKeyColumns(SqlTable table)
    {
        foreach (IOrmTypeMember part in table.Entity!.Key)
        {
            if (part is IOrmEntityNavigation reference)
            {
                SqlForeignKey key = table.ForeignKeys.Single(key => key.Navigation == reference);
                var column = table.FindColumn(key.Column) ?? key.TargetColumn;
                yield return (key.DefaultColumn, column with { Name = key.Column });
            }
            else
            {
                yield return (GetColumnName(part.Name), table.GetColumn(part));
            }
        }
    }

    private void AddTable<TEntity>(string? name, Action<SqlTableBuilder<TEntity>>? configure)
        where TEntity : class, IOrmEntity<TEntity>
    {
        SqlTableBuilder<TEntity> table = new(this, name);
        configure?.Invoke(table);
    }
}
