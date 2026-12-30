using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Database.Sql.Orm.Internal;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Internal;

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
    private readonly Dictionary<Type, EntityAccessor> _accessors = [];
    private readonly Dictionary<IOrmTypeMember, string> _columnTypes = [];
    private readonly List<(Type Entity, SqlSplitTableBuilder Table)> _splitTables = [];

    /// <summary>
    /// Initializes a builder for SQL tables, columns, foreign keys and join tables.
    /// </summary>
    public SqlModelBuilder()
    {
    }

    /// <summary>
    /// Declares an entity with a table named after its class.
    /// </summary>
    /// <typeparam name="TEntity">The entity class.</typeparam>
    /// <param name="configure">Optional declarations for the key, values and relationships.</param>
    /// <exception cref="InvalidOperationException">The entity is already declared or the model is built.</exception>
    public void Table<TEntity>(Action<SqlTableBuilder<TEntity>>? configure = null)
        where TEntity : class, IOrmEntity<TEntity>
        => AddTable(name: null, configure);

    /// <summary>
    /// Declares an entity with the selected table name.
    /// </summary>
    /// <remarks>
    /// Two classes can only use one table when each row is one object of both. They need a one-to-one relationship, and
    /// the key of one has to be the foreign key to the other, as in <c>HasForeignKey&lt;ProfileEntity&gt;("Id")</c>.
    /// </remarks>
    /// <typeparam name="TEntity">The entity class.</typeparam>
    /// <param name="name">The table name in the database.</param>
    /// <param name="configure">Optional declarations for the key, values and relationships.</param>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException">The name is empty or white space.</exception>
    /// <exception cref="InvalidOperationException">The entity is already declared or the model is built.</exception>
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
    /// <exception cref="InvalidOperationException">Keys, foreign keys or split tables are invalid, or a table has conflicting declarations.</exception>
    protected override IOrmModel CreateModel(IOrmModel model)
    {
        SqlOrmModel built = new(model);
        List<SqlOrmTable> tables = [];
        foreach (SqlOrmEntityType entity in built.Entities)
        {
            AddTables(entity, tables);
        }

        // A foreign key can refer to a table declared later. A join can in turn use that foreign key.
        foreach (SqlOrmEntityType entity in built.Entities)
        {
            AddForeignKeys(built, entity);
        }

        foreach (SqlOrmTable table in tables.Where(table => table.Entities.Count > 1))
        {
            EnsureOneRow(table);
        }

        foreach (SqlOrmEntityType entity in built.Entities)
        {
            EnsureKeyEnds(entity);
        }

        AddJoins(built, tables);
        SetPlaces(tables);
        built.Tables = tables.AsReadOnly();
        built.Maps = EntityMap.Create(built, _accessors);
        return built;
    }

    internal static bool IsManyToMany(IOrmEntityNavigation navigation) => navigation.IsCollection && navigation.Inverse.IsCollection;

    internal void CheckMutable() => EnsureNotBuilt();

    internal void SetColumnType(IOrmTypeMember value, string sqlType) => _columnTypes[value] = sqlType;

    internal IEnumerable<SqlSplitTableBuilder> GetSplitTables(IOrmEntityType entity)
        => _splitTables.Where(split => split.Entity == entity.Type).Select(split => split.Table);

    internal void AddSplitTable(IOrmEntityType entity, SqlSplitTableBuilder table) => _splitTables.Add((entity.Type, table));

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

    // Two entities with the same name share the table. The build checks later that they can.
    private static SqlOrmTable GetOrAddTable(List<SqlOrmTable> tables, string name)
    {
        SqlOrmTable? table = tables.Find(table => table.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (table is null)
        {
            table = new SqlOrmTable(name);
            tables.Add(table);
        }

        return table;
    }

    private void AddTables(SqlOrmEntityType entity, List<SqlOrmTable> tables)
    {
        SqlSplitTableBuilder[] splits = [.. GetSplitTables(entity)];
        IOrmTypeMember[] remaining = [.. entity.Values.Except(splits.SelectMany(split => split.Values))];
        EnsureUniqueNames(entity, remaining, StoredName, StringComparer.OrdinalIgnoreCase);
        SqlOrmTable table = GetOrAddTable(tables, GetName(entity.Declaration, name => name));
        table.Add(entity);
        Dictionary<IOrmTypeMember, SqlOrmColumn> columns = remaining.ToDictionary(value => value, value => AddColumn(table, StoredName(value), value));
        string type = entity.Type.Name;
        if (splits.Length > 0 && entity.Key.OfType<IOrmEntityNavigation>().FirstOrDefault() is { } reference)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.SplitKeyRelationship, type, reference.Name));
        }

        if (RepeatedColumnName(splits.Select(split => split.Name).Prepend(table.Name)) is { } taken)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.SplitTableRepeated, type, taken));
        }

        List<SqlOrmTable> splitTables = [];
        foreach (SqlSplitTableBuilder split in splits)
        {
            if (split.Values.FirstOrDefault(entity.Key.Contains) is { } selected)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.SplitKeySelected, type, selected.Name, split.Name));
            }

            if (entity.Version is { } version && split.Values.Contains(version))
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.SplitVersionSelected, type, version.Name, split.Name));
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
            if (RepeatedColumnName(split.Values.Select(SplitName).Concat(key)) is { } repeated)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.SplitKeyColumnRepeated,
                    type, split.Name, repeated));
            }

            SqlOrmTable splitTable = GetOrAddTable(tables, split.Name);
            splitTable.Add(entity);
            splitTable.Key = [.. entity.Key.Zip(key, (value, name) => AddColumn(splitTable, name, value))];
            foreach (IOrmTypeMember value in split.Values)
            {
                columns.Add(value, AddColumn(splitTable, SplitName(value), value));
            }

            splitTables.Add(splitTable);
        }

        entity.Table = table;
        entity.SplitTables = splitTables.AsReadOnly();
        entity.Columns = [.. entity.Values.Select(value => columns[value])];
    }

    private SqlOrmColumn AddColumn(SqlOrmTable table, string name, IOrmTypeMember value)
        => table.GetOrAddColumn(name, _columnTypes.GetValueOrDefault(value), value);

    private void AddForeignKeys(SqlOrmModel model, SqlOrmEntityType entity)
    {
        SqlOrmTable table = entity.Table;
        Dictionary<string, SqlOrmNavigation> references = new(StringComparer.OrdinalIgnoreCase);
        foreach (SqlOrmNavigation reference in entity.Navigations.Where(end => end.IsOnDependent))
        {
            if (reference.Target.Key is not [IOrmTypeMember key] || key is IOrmEntityNavigation)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ForeignKeyTargetInvalid,
                    entity.Type.Name, reference.Target.Type.Name));
            }

            IOrmTypeMember? property = ReferenceValue.Find(reference.Declaration, GetName, StoredName, StringComparer.OrdinalIgnoreCase);
            string defaultName = property?.Name ?? GetReferenceColumnName(reference.Name, GetColumnName(key.Name));
            string name = property is null ? GetName(reference.Declaration) ?? defaultName : StoredName(property);
            SqlOrmNavigation declared = model.Relationships.Contains(reference) ? reference : reference.Inverse;

            // Use the full path or explicit name because a second table can drop a prefix from its columns.
            // If only the column name identifies the property, prefer the first table when both have that column.
            property ??= entity.Values.Where(value => entity.GetColumn(value).Table == table).Concat(entity.Values)
                .FirstOrDefault(member => name.Equals(StoredName(member), StringComparison.OrdinalIgnoreCase));
            if (property is { } value)
            {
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

            if (!references.TryAdd(name, declared))
            {
                throw RepeatedColumn(Describe(references[name]));
            }

            InvalidOperationException RepeatedColumn(string other) => new(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ForeignKeyColumnRepeated, other, Describe(declared), name, table.Name));

            SqlOrmColumn target = reference.Target.GetColumn(key);
            reference.ForeignKey = new SqlOrmForeignKey(table.GetOrAddColumn(name, target.Type, reference), target, reference, defaultName);
            reference.Inverse.ForeignKey = reference.ForeignKey;
            table.Add(reference.ForeignKey);
        }

        table.Key = entity.KeyColumns;
        if (RepeatedColumnName(table.Key.Select(column => column.Name)) is { } repeated)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.KeyColumnRepeated, entity.Type.Name, repeated));
        }
    }

    // A table has the rows of one class. A further class has to be a part of the same rows: its key refers to them.
    private static void EnsureOneRow(SqlOrmTable table)
    {
        if (table.Entities.FirstOrDefault(entity => entity.Table != table) is { } split)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.SplitTableShared,
                split.Type.Name, table.Name, table.Entities.First(entity => entity != split).Type.Name));
        }

        SqlOrmEntityType[] owners = [.. table.Entities.Where(entity => entity.SharedKey is null)];
        if (owners.Length == 0)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.RowWithoutOwner,
                table.Entities[0].Type.Name, table.Entities[1].Type.Name, table.Name));
        }

        foreach (SqlOrmNavigation reference in owners.SelectMany(entity => entity.ForeignKeys).Select(key => key.Navigation))
        {
            if (!reference.Inverse.IsCollection && reference.Source != reference.Target && owners.Contains(reference.Target)
                && reference.Source.Key.Count == 1 && reference.Target.KeyColumns is [var id])
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.RowNotShared,
                    reference.Source.Type.Name, reference.Target.Type.Name, table.Name, id.Name));
            }
        }

        EnsureOneEntity(table.Name, owners);
        Dictionary<SqlOrmColumn, SqlOrmEntityType> columns = [];
        foreach (SqlOrmEntityType entity in table.Entities)
        {
            if (!entity.KeyColumns.SequenceEqual(owners[0].KeyColumns))
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.RowKeyDiffers,
                    owners[0].Type.Name, entity.Type.Name, table.Name, owners[0].KeyColumns[0].Name, entity.KeyColumns[0].Name));
            }

            foreach (SqlOrmColumn column in entity.Columns.Where(column => column.Table == table)
                .Concat(entity.ForeignKeys.Select(key => key.Column)).Except(table.Key))
            {
                if (!columns.TryAdd(column, entity))
                {
                    throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.RowColumnRepeated,
                        columns[column].Type.Name, entity.Type.Name, column.Name, table.Name));
                }
            }
        }
    }

    // The key of a row can be the key of another row, which can again be the key of another one, but not in a circle.
    private static void EnsureKeyEnds(SqlOrmEntityType entity)
    {
        HashSet<SqlOrmEntityType> seen = [];
        SqlOrmEntityType? next = entity;
        while (next is not null && seen.Add(next))
        {
            next = next.KeyColumns is [var key] ? next.ForeignKeys.FirstOrDefault(reference => reference.Column == key)?.Navigation.Target : null;
        }

        if (next is not null)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.KeyWithoutEnd, next.Type.Name));
        }
    }

    // A row can only be inserted after the rows it refers to, and only be deleted before them.
    private static void SetPlaces(List<SqlOrmTable> tables)
    {
        HashSet<SqlOrmTable> seen = [];
        int count = 0;
        tables.ForEach(Visit);

        void Visit(SqlOrmTable table)
        {
            if (seen.Add(table))
            {
                foreach (SqlOrmForeignKey key in table.ForeignKeys)
                {
                    Visit(key.TargetColumn.Table);
                }

                table.Place = ++count;
            }
        }
    }

    private void AddJoins(SqlOrmModel model, List<SqlOrmTable> tables)
    {
        Dictionary<string, SqlOrmNavigation> joins = new(StringComparer.OrdinalIgnoreCase);
        foreach (SqlOrmNavigation relationship in model.Relationships.Where(IsManyToMany))
        {
            SqlOrmNavigation first = string.CompareOrdinal(relationship.Source.Name, relationship.Target.Name) <= 0
                ? relationship : relationship.Inverse;
            string name = GetName(relationship.Declaration) ?? first.Source.Name + first.Target.Name;
            if (!joins.TryAdd(name, relationship))
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.JoinTableRepeated,
                    Describe(joins[name]), Describe(relationship), name));
            }

            Dictionary<string, (SqlOrmColumn Target, SqlOrmNavigation Navigation)> references = new(StringComparer.OrdinalIgnoreCase);
            // The columns for each entity take their names from the property on the other entity that leads to it.
            foreach (SqlOrmNavigation reference in new[] { first.Inverse, first })
            {
                foreach (var (part, target) in reference.Target.Key.Zip(reference.Target.KeyColumns))
                {
                    string property = part is SqlOrmNavigation { ForeignKey: { } key } ? key.DefaultName : GetColumnName(part.Name);
                    string column = GetReferenceColumnName(reference.Name, property);
                    if (!references.TryAdd(column, (target, reference)))
                    {
                        throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.JoinColumnRepeated,
                            Describe(relationship), name, column));
                    }
                }
            }

            // The join names are already unique, so any table with this name belongs to an entity. Its rows can be the pairs.
            SqlOrmTable? taken = tables.Find(table => table.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (taken is not null && !taken.Key.Select(column => column.Name).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(references.Keys))
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.JoinTableTaken,
                    Describe(relationship), name, taken.Entities[0].Type.Name));
            }

            SqlOrmTable join = taken ?? GetOrAddTable(tables, name);
            SqlOrmForeignKey[] keys = [.. references.Select(reference => new SqlOrmForeignKey(
                join.GetOrAddColumn(reference.Key, reference.Value.Target.Type, member: null), reference.Value.Target, reference.Value.Navigation, reference.Key))];
            Array.ForEach(keys, join.Add);
            if (taken is null)
            {
                join.Key = [.. keys.Select(key => key.Column)];
            }

            relationship.JoinTable = join;
            relationship.Inverse.JoinTable = join;
        }
    }

    private void AddTable<TEntity>(string? name, Action<SqlTableBuilder<TEntity>>? configure)
        where TEntity : class, IOrmEntity<TEntity>
    {
        SqlTableBuilder<TEntity> table = new(this, name);
        _accessors.Add(typeof(TEntity), new EntityAccessor<TEntity>());
        configure?.Invoke(table);
    }
}
